using System.Collections.Generic;
using System.Text.Json;
using System.Globalization;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

namespace Phantom.Workspaces.Agent.Gui.Controls;

/// <summary>
/// Builds the JSON command payloads the host posts into the browser-hosted chat-output page. Pure and
/// testable; the renderer control serializes operations with these helpers and delivers them through
/// the WebView bridge, where the page's <c>applyCommand</c> handler dispatches them.
/// </summary>
public static class ChatOutputBrowserCommands
{
    public const string UpdateType = "update";
    public const string RemoveType = "remove";
    public const string ScrollType = "scroll";
    public const string ThemeType = "theme";

    internal static string BeginGeneration(string generation)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "generation",
            ["generation"] = generation,
        });

    internal static string DetachActivity(string generation)
        => JsonSerializer.Serialize(new { type = "activity-detach", generation });

    internal static IEnumerable<string> Activity(ChatOutputActivityPatch patch, string generation)
    {
        yield return JsonSerializer.Serialize(new
        {
            type = "activity", generation, epoch = patch.Epoch,
            revision = patch.Revision.ToString(CultureInfo.InvariantCulture),
            reset = patch.Reset, root = patch.Root,
        });
        foreach (var invocation in patch.Invocations)
        {
            yield return JsonSerializer.Serialize(new
            {
                type = "activity-leaf", generation, epoch = patch.Epoch,
                revision = patch.Revision.ToString(CultureInfo.InvariantCulture),
                key = invocation.Key, state = invocation.State,
            });
            foreach (var chunk in invocation.Ancestors.Chunk(16))
                yield return JsonSerializer.Serialize(new
                {
                    type = "activity-ancestors", generation, epoch = patch.Epoch,
                    revision = patch.Revision.ToString(CultureInfo.InvariantCulture),
                    key = invocation.Key, ancestors = chunk,
                });
            yield return JsonSerializer.Serialize(new
            {
                type = "activity-commit", generation, epoch = patch.Epoch,
                revision = patch.Revision.ToString(CultureInfo.InvariantCulture), key = invocation.Key,
            });
        }
    }

    internal static string PatchToolContent(ChatOutputToolContentPatch patch, string generation)
    {
        var command = new Dictionary<string, object?>
        {
            ["type"] = "patch-tool",
            ["path"] = patch.Path,
            ["occurrence"] = patch.Occurrence,
            ["revision"] = patch.Revision.ToString(CultureInfo.InvariantCulture),
            ["summary"] = patch.SummaryHtml,
            ["body"] = patch.BodyHtml,
            ["inspector"] = patch.InspectorJson,
            ["pairSummary"] = patch.PairSummaryHtml,
            ["generation"] = generation,
        };
        if (patch.ExpectedDisplayPayload is not null)
            command["expectedDisplayPayload"] = patch.ExpectedDisplayPayload;
        if (patch.PreviousLiveCapture is not null)
        {
            command["previousLiveCapture"] = patch.PreviousLiveCapture;
            command["promotedLiveCapture"] = patch.PromotedLiveCapture;
        }
        if (patch.DisplayFailureHtml is not null)
            command["displayFailure"] = patch.DisplayFailureHtml;
        return JsonSerializer.Serialize(command);
    }

    internal static string MoveContent(ChatOutputContentMove move, string generation)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "move",
            ["path"] = move.Path,
            ["occurrence"] = move.Occurrence,
            ["destination"] = move.Destination,
            ["destinationOccurrence"] = move.DestinationOccurrence,
            ["before"] = move.Before,
            ["beforeOccurrence"] = move.BeforeOccurrence,
            ["generation"] = generation,
        });

    public static string Update(string path, string location, string content)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = UpdateType,
            ["path"] = path,
            ["location"] = location,
            ["content"] = content,
        });

    internal static string Update(string path, string location, string content, string generation)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = UpdateType,
            ["path"] = path,
            ["location"] = location,
            ["content"] = content,
            ["generation"] = generation,
        });

    public static string Remove(string path)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = RemoveType,
            ["path"] = path,
        });

    internal static string Remove(string path, string generation)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = RemoveType,
            ["path"] = path,
            ["generation"] = generation,
        });

    public static string Scroll()
        => JsonSerializer.Serialize(new Dictionary<string, object?> { ["type"] = ScrollType });

    public static string ScrollAutomatically()
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = ScrollType,
            ["automatic"] = true,
        });

    internal static string ScrollAutomatically(string generation)
        => JsonSerializer.Serialize(new { type = ScrollType, automatic = true, generation });

    public static string Theme(IReadOnlyDictionary<string, string> variables)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = ThemeType,
            ["variables"] = variables,
        });

    public static string Theme(string className)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = ThemeType,
            ["className"] = className,
        });
}
