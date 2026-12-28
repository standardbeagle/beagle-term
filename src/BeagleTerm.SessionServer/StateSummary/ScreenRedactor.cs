using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.Secrets;

namespace BeagleTerm.SessionServer.StateSummary;

/// <summary>
/// What of a terminal's screen may leave the host for a model: the visible text with every secret this daemon holds
/// and every live process token removed (<see cref="SecretText.Redact(string)"/> — the one redaction its output
/// already gets), and then anything that LOOKS like a credential, which no lease names: provider keys, bearer and
/// basic credentials, JWTs, private-key blocks, <c>password=</c>-style assignments, and long opaque tokens.
/// Deliberately over-eager: a model needs the shape of the screen to say what a program is doing, never a key, and a
/// hash or a path segment lost to <see cref="Redacted"/> costs nothing.
/// </summary>
internal static partial class ScreenRedactor
{
    internal const string Redacted = "[redacted]";

    /// <summary>The longest text sent: a screen is a few thousand characters; this is a bound, not a target.</summary>
    internal const int MaxChars = 6000;

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(-----END [A-Z ]*PRIVATE KEY-----|$)")]
    private static partial Regex PrivateKeyBlock();

    // Provider key shapes: Anthropic, OpenAI, GitHub, GitLab, Slack, AWS access keys, Google API keys, npm, Stripe.
    [GeneratedRegex(@"\b(sk-ant-[A-Za-z0-9_\-]{8,}|sk-(proj-)?[A-Za-z0-9_\-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_\-]{16,}|xox[abposr]-[A-Za-z0-9\-]{10,}|(AKIA|ASIA)[A-Z0-9]{16}|AIza[A-Za-z0-9_\-]{30,}|npm_[A-Za-z0-9]{30,}|[rs]k_(live|test)_[A-Za-z0-9]{16,})")]
    private static partial Regex ProviderKey();

    [GeneratedRegex(@"(?i)\b(bearer|basic|token)(\s+)[A-Za-z0-9\-._~+/]{12,}=*")]
    private static partial Regex AuthScheme();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_\-]{6,}\.[A-Za-z0-9_\-]{6,}\.[A-Za-z0-9_\-]{6,}")]
    private static partial Regex Jwt();

    // key=value / key: value where the key names a secret; the value runs to whitespace or a quote.
    [GeneratedRegex(@"(?i)\b([A-Za-z0-9_\-]*(password|passwd|pwd|secret|token|api[_\-]?key|access[_\-]?key|private[_\-]?key|auth|credential|session)[A-Za-z0-9_\-]*)(\s*[=:]\s*)(""[^""]*""|'[^']*'|[^\s""']+)")]
    private static partial Regex SecretAssignment();

    // A command line's option with a value of its own: --password x, --api-key x, -token x.
    [GeneratedRegex(@"(?i)(?<![\w\-])(--?[a-z0-9\-]*(password|passwd|passphrase|pwd|secret|token|api-?key|access-?key|credential)[a-z0-9\-]*)(\s+)(?!-)(""[^""]*""|'[^']*'|\S+)")]
    private static partial Regex SecretOption();

    // sshpass -p x
    [GeneratedRegex(@"(?i)\b(sshpass\s+-p\s*)(""[^""]*""|'[^']*'|\S+)")]
    private static partial Regex SshPass();

    // curl's -u user:password
    [GeneratedRegex(@"(?<![\w\-])((-u|--user)[\s=]+[""']?[^\s:""']+:)[^\s""']+")]
    private static partial Regex UserOption();

    // A URL's userinfo: scheme://user:password@host.
    [GeneratedRegex(@"(?i)\b([a-z][a-z0-9+.\-]*://)([^/\s:@]+):([^/\s@]+)@")]
    private static partial Regex UrlCredentials();

    // A long opaque run with letters AND digits (40+ chars of base64/hex/urlsafe): a token more often than not.
    [GeneratedRegex(@"\b(?=[A-Za-z0-9+/_\-]*[0-9])(?=[A-Za-z0-9+/_\-]*[A-Za-z])[A-Za-z0-9+/_\-]{40,}={0,2}")]
    private static partial Regex OpaqueToken();

    // As SecretAssignment, for what a person writes: names that are always a secret's, and a value long enough to be one.
    [GeneratedRegex(@"(?i)\b[A-Za-z0-9_\-]*(password|passwd|pwd|secret|token|api[_\-]?key|access[_\-]?key|private[_\-]?key|credential)[A-Za-z0-9_\-]*\s*[=:]\s*[""']?[^\s""']{8,}")]
    private static partial Regex WrittenSecret();

    /// <summary>
    /// Whether what a person wrote holds a credential: one this daemon holds, or one by its shape. Less eager than <see cref="Redact"/>: it decides whether
    /// the text may be kept at all, so a commit's hash, a path and "basic understanding" are not credentials.
    /// </summary>
    internal static bool HoldsCredential(string text) =>
        SecretText.Redact(text) != text || PrivateKeyBlock().IsMatch(text) || ProviderKey().IsMatch(text) || Jwt().IsMatch(text) || UrlCredentials().IsMatch(text)
        || WrittenSecret().IsMatch(text) || AuthScheme().Matches(text).Any(m => m.ValueSpan.IndexOfAnyInRange('0', '9') >= 0)
        || OpaqueToken().Matches(text).Any(m => !m.Value.Contains('/') && !m.Value.All(char.IsAsciiHexDigit));

    /// <summary>The screen as it may be sent; never longer than <see cref="MaxChars"/> (the bottom is kept: it is where the program is).</summary>
    public static string Redact(string screen)
    {
        if (string.IsNullOrEmpty(screen)) return "";
        var text = SecretText.Redact(screen);
        text = PrivateKeyBlock().Replace(text, Redacted);
        text = ProviderKey().Replace(text, Redacted);
        text = AuthScheme().Replace(text, m => m.Groups[1].Value + m.Groups[2].Value + Redacted);
        text = Jwt().Replace(text, Redacted);
        text = UrlCredentials().Replace(text, m => m.Groups[1].Value + Redacted + "@");
        text = SecretAssignment().Replace(text, m => m.Groups[1].Value + m.Groups[3].Value + Redacted);
        text = SecretOption().Replace(text, m => m.Groups[1].Value + m.Groups[3].Value + Redacted);
        text = SshPass().Replace(text, m => m.Groups[1].Value + Redacted);
        text = UserOption().Replace(text, m => m.Groups[1].Value + Redacted);
        text = OpaqueToken().Replace(text, Redacted);
        return text.Length <= MaxChars ? text : text[^MaxChars..];
    }
}
