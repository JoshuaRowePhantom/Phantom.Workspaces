using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal static class ChatOutputLazyToolBody
{
    internal sealed record LiveCapture(AgentDisplayToolPayloadReference Reference, string Version);

    internal sealed class LiveDisclosure
    {
        private readonly object gate = new();
        private readonly Dictionary<(string Target, LiveCapture Capture),
            WeakReference<AIContent>> captures = [];
        private int sweepAt = 256;
        internal volatile ChatOutputHtmlRenderer.ToolFormattingObserver? FormattingObserver;

        internal void Register(string target, LiveCapture capture, AIContent content)
        {
            lock (this.gate)
            {
                this.captures[(target, capture)] = new(content);
                if (this.captures.Count < this.sweepAt) return;
                foreach (var pair in this.captures.Where(pair => !pair.Value.TryGetTarget(out _)).ToArray())
                    this.captures.Remove(pair.Key);
                this.sweepAt = Math.Max(256, this.captures.Count * 2);
            }
        }

        internal AIContent? Find(string target, LiveCapture expected)
        {
            lock (this.gate)
                return this.captures.TryGetValue((target, expected), out var capture) &&
                    capture.TryGetTarget(out var content) ? content : null;
        }
    }

    // The owner worker and its virtual-history worker share the document's disclosure scope.
    internal static readonly AsyncLocal<LiveDisclosure?> CurrentDisclosure = new();

    internal static AIContent ResolveForRender(AIContent content)
        => CurrentDisclosure.Value is null ? AgentLiveToolBody.Resolve(content) : content;

    internal static void Mark(AgentDisplayHistoryMessage row)
        => AgentDisplayHistorySerialization.MarkLazyPayloads(row);

    internal static AgentDisplayToolPayloadReference? Reference(AIContent content)
        => AgentLiveToolBody.Available(content) is { } body
            ? CurrentDisclosure.Value is null ? null : body.Reference
            : AgentDisplayHistorySerialization.LazyPayloadReference(content);

    private static LiveCapture Capture(AgentLiveToolBody.Body body)
        => new(body.Reference, body.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));

    internal static ChatOutputToolContentPatch RetainDisclosedCapture(
        ChatOutputToolContentPatch patch, AIContent before, AIContent after)
    {
        if (CurrentDisclosure.Value is null ||
            AgentLiveToolBody.Available(before) is not { } previous ||
            AgentLiveToolBody.Available(after) is not { } current ||
            previous.Version != current.Version || !ReferenceEquals(previous.Content, current.Content))
            return patch;
        return patch with
        {
            PreviousLiveCapture = JsonSerializer.Serialize(Capture(previous)),
            PromotedLiveCapture = JsonSerializer.Serialize(Capture(current)),
        };
    }

    internal static string RenderMarker(AIContent content, AgentDisplayToolPayloadReference reference, string target)
    {
        if (CurrentDisclosure.Value is { } disclosure && AgentLiveToolBody.Available(content) is { } body)
        {
            var capture = Capture(body);
            disclosure.Register(target, capture, body.Content);
            return "<span hidden id=\"" + System.Net.WebUtility.HtmlEncode(target) +
                "-lazy\" data-live-tool-payload data-display-tool-payload=\"" +
                System.Net.WebUtility.HtmlEncode(JsonSerializer.Serialize(capture)) + "\"></span>";
        }
        return Placeholder(reference, target);
    }

    internal static string Placeholder(AgentDisplayToolPayloadReference reference, string target, string? failure = null)
        => "<div id=\"" + System.Net.WebUtility.HtmlEncode(target) + "-lazy\" data-display-tool-payload=\"" +
            System.Net.WebUtility.HtmlEncode(JsonSerializer.Serialize(reference)) +
            "\">" + (failure is null ? "Expand to load complete tool content." :
                "Unable to load complete tool content (" + System.Net.WebUtility.HtmlEncode(failure) +
                "). <button type=\"button\" data-display-tool-retry>Retry</button>") + "</div>";

    internal static string LiveUnavailable(string target, string capture)
        => "<div id=\"" + System.Net.WebUtility.HtmlEncode(target) +
            "-lazy\" data-live-tool-payload data-display-tool-payload=\"" +
            System.Net.WebUtility.HtmlEncode(capture) + "\" role=\"status\">" +
            "Live tool content is unavailable. <button type=\"button\" data-display-tool-retry>Retry</button></div>";
}
