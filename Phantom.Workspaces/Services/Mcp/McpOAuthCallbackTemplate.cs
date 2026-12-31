using System.Globalization;
using System.Text.RegularExpressions;
using System.Web;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Services.Mcp;

internal sealed record McpOAuthCallbackTemplate
{
    private const string Origin = "http://127.0.0.1:";
    private static readonly Regex LiteralTarget = new(
        @"\A/(?:[A-Za-z0-9._~!$&'()*+,;=:@/-]|%[0-9A-Fa-f]{2})*(?:\?(?:[A-Za-z0-9._~!$&'()*+,;=:@/?-]|%[0-9A-Fa-f]{2})*)?\z",
        RegexOptions.NonBacktracking);
    private static readonly HashSet<string> ResponseKeys = new(StringComparer.OrdinalIgnoreCase)
        { "state", "code", "error", "error_description", "error_uri", "iss", "session_state", "response" };
    private static readonly UriCreationOptions LiteralOptions = new() { DangerousDisablePathAndQueryCanonicalization = true };
    private readonly string target;

    private McpOAuthCallbackTemplate(int port, string target) => (this.Port, this.target) = (port, target);

    internal static McpOAuthCallbackTemplate Automatic { get; } = new(0, "/callback");
    internal int Port { get; }
    internal string Identity => Origin + (this.Port == 0 ? "{port}" : this.Port.ToString(CultureInfo.InvariantCulture)) + this.target;
    internal string CompatibilitySuffix => this == Automatic ? "" : $"|mcp-callback-v1:{this.Identity}";

    internal static McpOAuthCallbackTemplate Select(PhantomOAuthConnection? connection, string? platform = null)
    {
        platform ??= OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" :
            OperatingSystem.IsLinux() ? "linux" : "";
        var selected = connection?.CallbackUrlTemplateByPlatform?.GetValueOrDefault(platform);
        return Parse(string.IsNullOrWhiteSpace(selected) ? connection?.CallbackUrlTemplate : selected);
    }

    internal static McpOAuthCallbackTemplate Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return Automatic; }
        if (!value.StartsWith(Origin, StringComparison.Ordinal)) { throw InvalidTemplate(); }
        var remainder = value.AsSpan(Origin.Length);
        var boundary = remainder.IndexOfAny('/', '?');
        var portText = boundary < 0 ? remainder : remainder[..boundary];
        var port = 0;
        if (!portText.SequenceEqual("{port}") &&
            (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) ||
                port is < 1 or > 65535 ||
                !portText.SequenceEqual(port.ToString(CultureInfo.InvariantCulture))))
        {
            throw InvalidTemplate();
        }
        var target = boundary < 0 ? "" : remainder[boundary..].ToString();
        if (!LiteralTarget.IsMatch(target) ||
            PathOf(target).Split('/').Any(segment => Uri.UnescapeDataString(segment) is "." or ".."))
        {
            throw InvalidTemplate();
        }
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (QueryOf(target) is { } query)
        {
            foreach (var part in query.Split('&'))
            {
                var key = QueryKey(part);
                if (key.Length == 0 || key.Any(char.IsControl) || ResponseKeys.Contains(key) || !keys.Add(key))
                {
                    throw InvalidTemplate();
                }
            }
        }
        var template = new McpOAuthCallbackTemplate(port, target);
        // The SDK sends Uri.ToString() in both requests; reject forms it cannot faithfully send.
        _ = template.Resolve(port == 0 ? 49152 : port);
        return template;
    }

    internal Uri Resolve(int boundPort)
    {
        var text = Origin + boundPort.ToString(CultureInfo.InvariantCulture) + this.target;
        var uri = LiteralUri(text);
        return uri.ToString() == text ? uri : throw InvalidTemplate();
    }

    internal Uri? Match(Uri redirect, string rawTarget)
    {
        if (!LiteralTarget.IsMatch(rawTarget) || PathOf(rawTarget) != PathOf(this.target)) { return null; }
        var parts = QueryOf(rawTarget)?.Split('&') ?? [];
        if (QueryOf(this.target) is { } fixedQuery)
        {
            var expected = fixedQuery.Split('&');
            var keys = expected.Select(QueryKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!parts.Where(part => keys.Contains(QueryKey(part))).SequenceEqual(expected)) { return null; }
        }
        return LiteralUri(Origin + redirect.Port.ToString(CultureInfo.InvariantCulture) + rawTarget);
    }

    internal static Uri LiteralUri(string text) => new(text, LiteralOptions);

    private static string PathOf(string target) => target.Split('?', 2)[0];
    private static string? QueryOf(string target) => target.IndexOf('?') is var index && index >= 0 ? target[(index + 1)..] : null;
    private static string QueryKey(string part) => HttpUtility.UrlDecode(part.Split('=', 2)[0]);
    private static FormatException InvalidTemplate() => new(
        "Invalid MCP OAuth callback URL template. Use a supported IPv4 loopback callback matching the approved application registration.");
}

internal sealed class McpOAuthCallbackUnavailableException() : InvalidOperationException(
    "The configured MCP OAuth callback port could not be opened. Close the competing sign-in or application, then restart sign-in.");
