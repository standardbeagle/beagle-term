using System.Text.RegularExpressions;

namespace BeagleTerm.Capabilities;

/// <summary>
/// The one rule for a Claude sign-in link. Asked on the host, of what a program there handed over, and again by the window before it
/// opens it: a host may be anybody's by then.
/// </summary>
public static partial class ClaudeSignInLink
{
    private const int MaxLinkChars = 8192;

    /// <summary>Claude Code's own public OAuth client id: the only one whose request is opened.</summary>
    public const string ClaudeCodeClient = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";

    private static readonly HashSet<string> SignInPages = new(StringComparer.Ordinal)
        { "claude.ai/oauth/authorize", "claude.com/cai/oauth/authorize", "platform.claude.com/oauth/authorize" };

    /// <summary>
    /// The host port a sign-in link returns to, or null when it is anything but Claude Code's own authorize request returning to
    /// this host's own loopback. The link comes from a program on a host and is opened in the user's signed-in browser, so no other page of
    /// Claude's, no other client and no doubled parameter gets through.
    /// </summary>
    public static int? CallbackPort(string? link)
    {
        if (link is null || link.Length > MaxLinkChars || !LinkShape().IsMatch(link) || !Uri.TryCreate(link, UriKind.Absolute, out var u)) return null;
        if (u.Scheme != Uri.UriSchemeHttps || !u.IsDefaultPort || u.UserInfo.Length > 0 || !SignInPages.Contains(u.Host + u.AbsolutePath)) return null;
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in u.Query.TrimStart('?').Split('&'))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0 || !query.TryAdd(Uri.UnescapeDataString(pair[..eq]), Uri.UnescapeDataString(pair[(eq + 1)..]))) return null;
        }
        return query.GetValueOrDefault("client_id") == ClaudeCodeClient && query.GetValueOrDefault("response_type") == "code"
            && query.GetValueOrDefault("state") is { Length: > 0 }
            && Uri.TryCreate(query.GetValueOrDefault("redirect_uri"), UriKind.Absolute, out var back) && back.Scheme == Uri.UriSchemeHttp
            && back.Host is "localhost" or "127.0.0.1" && back.AbsolutePath == "/callback" && !back.IsDefaultPort ? back.Port : null;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9:/?&=%+._~-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex LinkShape();
}
