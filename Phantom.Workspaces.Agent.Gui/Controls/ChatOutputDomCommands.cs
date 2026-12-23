using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

namespace Phantom.Workspaces.Agent.Gui.Controls;

internal static class ChatOutputDomCommands
{
    internal const int MaximumScalarCharacters = 2048;
    internal const int MaximumEncodedMessageBytes = 32 * 1024;

    internal static long EncodedBytes(string message)
        => Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(message));

    internal static IEnumerable<string> Update(string path, string location, string content, string generation)
    {
        if (content.Length <= MaximumScalarCharacters &&
            (location is "history-position" or "tool-segment-owner" || IsBoundedFragment(content)))
        {
            var command = ChatOutputBrowserCommands.Update(path, location, content, generation);
            if (EncodedBytes(command) <= MaximumEncodedMessageBytes)
            {
                yield return command;
                yield break;
            }
        }
        if (location is "history-position" or "tool-segment-owner")
            throw new InvalidDataException("A scalar history mutation exceeded its native message bound.");
        foreach (var command in Encode(path, generation, UpdateOperations())) yield return command;

        IEnumerable<object?[]> UpdateOperations()
        {
            yield return ["begin", path, location];
            foreach (var operation in Render(content)) yield return operation;
            yield return ["end"];
        }
    }

    private static bool IsBoundedFragment(string content)
    {
        var parser = new HtmlParser();
        using var document = parser.ParseDocument("");
        var pending = new Stack<INode>(parser.ParseFragment(content, document.CreateElement("div")));
        var count = 0;
        while (pending.TryPop(out var node))
        {
            if (++count > 32) return false;
            foreach (var child in node.ChildNodes) pending.Push(child);
        }
        return true;
    }

    internal static IEnumerable<string> Patch(ChatOutputToolContentPatch patch, string generation)
    {
        var failed = patch.ExpectedDisplayPayload is not null && patch.DisplayFailureHtml is not null;
        foreach (var command in Encode(patch.Path, generation, PatchOperations())) yield return command;

        IEnumerable<object?[]> PatchOperations()
        {
            yield return ["patch-begin", new
            {
                path = patch.Path, occurrence = patch.Occurrence,
                revision = patch.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                generation, expectedDisplayPayload = patch.ExpectedDisplayPayload,
                previousLiveCapture = patch.PreviousLiveCapture, promotedLiveCapture = patch.PromotedLiveCapture,
                summary = "", body = "", inspector = (string?)null,
                pairSummary = patch.PairSummaryHtml is null ? null : "",
                displayFailure = (string?)null,
                streamedFailure = failed,
            }];
            if (failed)
            {
                yield return ["region", "failure"];
                foreach (var operation in Render(patch.DisplayFailureHtml!)) yield return operation;
            }

            else
            {
                foreach (var operation in Region("summary", patch.SummaryHtml)) yield return operation;
                if (patch.PairSummaryHtml is { } pair)
                {
                    foreach (var operation in Region("pair", pair)) yield return operation;
                }
                foreach (var operation in Region("body", patch.BodyHtml)) yield return operation;
                if (patch.InspectorJson is { } inspector)
                {
                    if (inspector.Length <= MaximumScalarCharacters) yield return ["inspector", inspector];
                    else
                    {
                        yield return ["inspector-start"];
                        foreach (var part in Parts(inspector)) yield return ["inspector-part", part];
                        yield return ["inspector-end"];
                    }
                }
                else yield return ["inspector-clear"];
            }
            yield return ["patch-end", failed];
            yield return ["end"];
        }
    }

    internal static IEnumerable<string> TextUpdate(string path, string location, string elementId,
        IEnumerable<string> immutableSource, string generation)
    {
        return Encode(path, generation, Operations());
        IEnumerable<object?[]> Operations()
        {
            yield return ["begin", path, location];
            yield return ["open", "http://www.w3.org/1999/xhtml", "div"];
            yield return ["attribute", "id", elementId, null];
            yield return ["attach"];
            string? trailing = null;
            foreach (var sourcePart in immutableSource)
            {
                if (sourcePart.Length > MaximumScalarCharacters)
                    throw new InvalidDataException("A streamed text source exceeded its bounded part contract.");
                var text = trailing is null ? sourcePart : trailing + sourcePart;
                trailing = null;
                if (text.Length > 0 && char.IsHighSurrogate(text[^1]))
                {
                    trailing = text[^1].ToString();
                    text = text[..^1];
                }
                foreach (var part in Parts(text)) yield return ["text", part];
            }
            if (trailing is not null)
                throw new InvalidDataException("A streamed text source ended inside a surrogate pair.");
            yield return ["close"];
            yield return ["end"];
        }
    }

    private static IEnumerable<object?[]> Region(string name, string html)
    {
        var parser = new HtmlParser();
        using var document = parser.ParseDocument("");
        var context = document.CreateElement("div");
        context.InnerHtml = html;
        var canonical = context.InnerHtml;
        var hash = Fingerprint(canonical);
        yield return ["region", name, hash,
            canonical.Length <= MaximumScalarCharacters && IsBoundedFragment(canonical) ? canonical : null];
        foreach (var operation in Render(html)) yield return operation;
        yield return ["region-end", hash];
    }

    internal static IEnumerable<string> SourceUpdate(string path, string location,
        IEnumerable<ChatOutputSourceOperation> source, string generation)
    {
        return Encode(path, generation, Operations());
        IEnumerable<object?[]> Operations()
        {
            yield return ["begin", path, location];
            foreach (var operation in SourceOperations(source)) yield return operation;
            yield return ["end"];
        }
    }

    private static IEnumerable<object?[]> SourceOperations(IEnumerable<ChatOutputSourceOperation> source)
    {
        foreach (var operation in source)
        {
            switch (operation.Kind)
            {
                case ChatOutputSourceOperationKind.Open:
                    yield return ["open", "http://www.w3.org/1999/xhtml", operation.Name];
                    break;
                case ChatOutputSourceOperationKind.Attribute:
                    if (operation.Name is null || operation.Value is null ||
                        operation.Name.Length > MaximumScalarCharacters || operation.Value.Length > MaximumScalarCharacters)
                        throw new InvalidDataException("A canonical metadata attribute exceeded its scalar contract.");
                    yield return ["attribute", operation.Name, operation.Value, null];
                    break;
                case ChatOutputSourceOperationKind.Attach:
                    yield return ["attach"];
                    break;
                case ChatOutputSourceOperationKind.Text:
                    ArgumentNullException.ThrowIfNull(operation.Value);
                    if (operation.Length is < 0 || operation.Length > operation.Value.Length)
                        throw new InvalidDataException("A canonical text range exceeded its source owner.");
                    foreach (var part in Parts(operation.Value, operation.Length)) yield return ["text", part];
                    break;
                case ChatOutputSourceOperationKind.Close:
                    yield return ["close"];
                    break;
                default:
                    throw new InvalidDataException("An unknown canonical source operation was submitted.");
            }
        }
    }

    private static string Fingerprint(string html)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(html)));

    private static IEnumerable<object?[]> Render(string content)
    {
        // Parse the renderer's complete, sanitized HTML off the UI owner with an HTML5 parser.
        // Native receives tree operations, never transport fragments reassembled into innerHTML.
        var parser = new HtmlParser();
        using var document = parser.ParseDocument("");
        var nodes = parser.ParseFragment(content, document.CreateElement("div"));
        var pending = new Stack<(INode Node, bool Close)>();
        var fragment = new StringBuilder();
        var fragmentNodes = 0;
        foreach (var node in nodes.Reverse()) pending.Push((node, false));
        while (pending.TryPop(out var item))
        {
            if (!item.Close)
            {
                if (item.Node is IElement body && body.ClassList.Contains("chat-collapsible-body"))
                    body.SetAttribute("data-chat-fragment-hash", Fingerprint(body.InnerHtml));
                if (SmallFragment(item.Node, document) is { } small)
                {
                    if (fragmentNodes + small.Nodes > 32 ||
                        fragment.Length + small.Html.Length > MaximumScalarCharacters)
                    {
                        yield return ["html", fragment.ToString()];
                        fragment.Clear();
                        fragmentNodes = 0;
                    }
                    fragment.Append(small.Html);
                    fragmentNodes += small.Nodes;
                    continue;
                }
            }
            if (fragment.Length != 0)
            {
                yield return ["html", fragment.ToString()];
                fragment.Clear();
                fragmentNodes = 0;
            }
            if (item.Close)
            {
                yield return ["close"];
                continue;
            }
            if (item.Node is IElement element)
            {
                yield return ["open", element.NamespaceUri, element.LocalName];
                foreach (var attribute in element.Attributes)
                {
                    if (attribute.Value.Length <= MaximumScalarCharacters)
                        yield return ["attribute", attribute.Name, attribute.Value, attribute.NamespaceUri];
                    else if (attribute.Name == "data-details-target")
                    {
                        yield return ["inspector-start"];
                        foreach (var part in Parts(attribute.Value))
                            yield return ["inspector-part", part];
                        yield return ["inspector-end"];
                    }
                    else if (IsSemanticAttribute(attribute))
                    {
                        yield return ["attribute-start", attribute.Name, attribute.NamespaceUri];
                        foreach (var part in Parts(attribute.Value)) yield return ["attribute-part", part];
                        yield return ["attribute-end"];
                    }
                    else
                        throw new InvalidDataException($"The generated '{attribute.Name}' attribute exceeds the bounded native scalar contract.");
                }
                yield return ["attach"];
                pending.Push((element, true));
                foreach (var child in element.ChildNodes.Reverse()) pending.Push((child, false));
            }
            else if (item.Node is IText text)
            {
                foreach (var part in Parts(text.Data)) yield return ["text", part];
            }
            else if (item.Node is IComment comment)
            {
                foreach (var part in Parts(comment.Data)) yield return ["comment", part];
            }
            else
                throw new InvalidDataException($"Unsupported generated HTML node: {item.Node.NodeType}.");
        }
        if (fragment.Length != 0) yield return ["html", fragment.ToString()];
    }

    private static bool IsSemanticAttribute(IAttr attribute)
    {
        if (attribute.NamespaceUri == "http://www.w3.org/XML/1998/namespace")
            return attribute.LocalName is "lang" or "space";
        if (attribute.NamespaceUri == "http://www.w3.org/1999/xlink") return attribute.LocalName == "href";
        if (attribute.NamespaceUri == "http://www.w3.org/2000/xmlns/") return true;
        if (!string.IsNullOrEmpty(attribute.NamespaceUri)) return false;
        // Only native semantic fields get the user-authorized atomic assignment. In
        // particular, application data, executable code and embedded HTML never do.
        return attribute.Name.StartsWith("aria-", StringComparison.Ordinal) || attribute.Name is
            "href" or "src" or "srcset" or "title" or "alt" or "class" or "lang" or "id" or "style" or
            "name" or "value" or "placeholder" or "download" or "rel" or "media" or "type" or "pattern" or
            "action" or "formaction" or "poster" or "cite" or "headers" or "for" or "usemap" or "label" or
            "summary" or "datetime" or "ping" or "sandbox" or "accept" or "accept-charset" or "sizes" or
            "autocomplete" or "integrity" or "nonce" or "role" or "dir" or "slot" or "part" or "content";
    }

    private static IEnumerable<string> Encode(string path, string generation, IEnumerable<object?[]> operations)
    {
        var stream = Guid.NewGuid().ToString("N");
        var sequence = 0;
        foreach (var operation in operations)
        {
            var command = JsonSerializer.Serialize(new
            {
                type = "dom", path, generation, stream, sequence = sequence++, operation,
            });
            if (EncodedBytes(command) > MaximumEncodedMessageBytes)
                throw new InvalidDataException("A structural mutation exceeded its escaped native message bound.");
            yield return command;
        }
    }

    internal static IEnumerable<string> Parts(string text, int? sourceLength = null)
    {
        var end = sourceLength ?? text.Length;
        for (var start = 0; start < end;)
        {
            var length = Math.Min(MaximumScalarCharacters, end - start);
            if (start + length < end && char.IsHighSurrogate(text[start + length - 1]) &&
                char.IsLowSurrogate(text[start + length])) length--;
            yield return text.Substring(start, length);
            start += length;
        }
    }

    private static (string Html, int Nodes)? SmallFragment(INode root, IDocument document)
    {
        var nodes = new Stack<INode>();
        nodes.Push(root);
        var count = 0;
        var characters = 0;
        while (nodes.TryPop(out var node))
        {
            if (++count > 32) return null;
            characters += node switch { IText text => text.Data.Length, IComment comment => comment.Data.Length, _ => 0 };
            if (node is IElement current)
                foreach (var attribute in current.Attributes) characters += attribute.Name.Length + attribute.Value.Length;
            if (characters > MaximumScalarCharacters) return null;
            foreach (var child in node.ChildNodes) nodes.Push(child);
        }
        var container = document.CreateElement("div");
        container.AppendChild(root.Clone(true));
        var html = container.InnerHtml;
        return html.Length <= MaximumScalarCharacters ? (html, count) : null;
    }
}
