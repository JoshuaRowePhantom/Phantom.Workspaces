using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Markdig;
using Markdig.Syntax;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal readonly record struct MarkdownFormattingResult(string Html, bool IsFallback);

internal static class ChatMarkdownFormatter
{
    private const string DepthLimitMessage =
        "Markdown elements in the input are too deeply nested - depth limit exceeded. Input is most likely not sensible or is a very large table.";

    internal static MarkdownFormattingResult Format(
        string text,
        MarkdownPipeline pipeline,
        string contentKind,
        string? contentId = null)
    {
        MarkdownDocument document;
        try
        {
            document = Markdown.Parse(text, pipeline);
        }
        catch (ArgumentException exception) when (IsDepthLimit(exception))
        {
            return Fallback(text, "parse", contentKind, contentId);
        }

        try
        {
            return new(document.ToHtml(pipeline)
                .Replace("<pre>", "<pre class=\"chat-scroll-x\">", StringComparison.Ordinal)
                .Replace("<table>", "<table class=\"chat-scroll-x\">", StringComparison.Ordinal)
                .TrimEnd('\n', '\r'), false);
        }
        catch (ArgumentException exception) when (IsDepthLimit(exception))
        {
            return Fallback(text, "ast-render", contentKind, contentId);
        }
    }

    // Markdig.Signed 1.0.0 has no dedicated guard exception. Revalidate this exact
    // contract on upgrades; identical text from an extension is not its depth guard.
    internal static bool IsDepthLimit(ArgumentException exception)
        => exception.GetType() == typeof(ArgumentException) &&
            exception.Message == DepthLimitMessage &&
            exception.TargetSite is { } origin &&
            origin.DeclaringType?.Assembly == typeof(Markdown).Assembly &&
            origin.DeclaringType.FullName == "Markdig.Helpers.ThrowHelper" &&
            origin.Name.StartsWith("<CheckDepthLimit>g__DepthLimitExceeded", StringComparison.Ordinal);

    private static MarkdownFormattingResult Fallback(
        string text,
        string stage,
        string contentKind,
        string? contentId)
    {
        var lines = 1;
        var openingBrackets = 0;
        var closingBrackets = 0;
        for (var index = 0; index < text.Length; index++)
        {
            switch (text[index])
            {
                case '\r':
                    if (index + 1 == text.Length || text[index + 1] != '\n') lines++;
                    break;
                case '\n': lines++; break;
                case '[': openingBrackets++; break;
                case ']': closingBrackets++; break;
            }
        }
        var correlation = contentId is null ? "none" :
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contentId)))[..16];
        Trace.TraceWarning(
            "Markdown formatting fallback: guard=MarkdigDepthLimit; stage={0}; kind={1}; source={2}; characters={3}; lines={4}; openingBrackets={5}; closingBrackets={6}",
            stage, contentKind, correlation, text.Length, lines, openingBrackets, closingBrackets);
        return new("<div class=\"chat-markdown-fallback\" role=\"note\">Markdown formatting unavailable; showing original text.</div>" +
            "<pre class=\"chat-markdown-fallback-text chat-scroll-x\">" +
            ChatOutputHtmlRenderer.HtmlEscape(text) + "</pre>", true);
    }
}
