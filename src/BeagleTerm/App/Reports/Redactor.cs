using System.Text.RegularExpressions;

namespace BeagleTerm.App.Reports;

/// <summary>
/// Scrubs what a bug report must not carry out of the machine: the user's home path and name, the
/// machine name, credentials, private-key blocks, e-mail addresses and non-loopback IPv4 addresses.
///
/// <para>
/// It is deliberately blunt. A report is read by a person deciding whether to send it, and by someone
/// who was not there; a log line that loses one harmless word is a better failure than a token that
/// reaches an issue tracker. Everything here is a replacement of text, so it can run over any string
/// (a log tail, a stack trace, a JSON blob) without knowing its shape.
/// </para>
/// </summary>
internal sealed partial class Redactor
{
    private readonly string? _userProfile;
    private readonly string? _userName;
    private readonly string? _machineName;

    public Redactor(string? userProfile, string? userName, string? machineName)
    {
        _userProfile = Normalize(userProfile);
        _userName = Normalize(userName);
        _machineName = Normalize(machineName);
    }

    /// <summary>A redactor for the machine this process runs on.</summary>
    public static Redactor ForThisMachine() => new(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.UserName,
        Environment.MachineName);

    public string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";

        // Whole secrets first: a private key block or an Authorization header must go before the
        // generic passes below chew pieces out of it.
        var s = PrivateKeyBlock().Replace(text, "<redacted private key>");
        s = AuthorizationHeader().Replace(s, "${name}: <redacted>");
        s = BearerToken().Replace(s, "Bearer <redacted>");
        s = KnownTokenShape().Replace(s, "<redacted token>");
        s = MoshKey().Replace(s, "${before}<redacted>");
        s = SecretAssignment().Replace(s, m => $"{m.Groups["name"].Value}{m.Groups["sep"].Value}{m.Groups["q"].Value}<redacted>{m.Groups["q"].Value}");
        s = UrlCredentials().Replace(s, "${scheme}<redacted>@");

        // Then who and where.
        if (_userProfile is not null) s = ReplaceIgnoreCase(s, _userProfile, "~");
        if (_userProfile is not null) s = ReplaceIgnoreCase(s, _userProfile.Replace('\\', '/'), "~");
        s = HomeDirectory().Replace(s, "${root}~");
        if (_machineName is not null) s = ReplaceWord(s, _machineName, "<host>");
        if (_userName is not null && _userName.Length >= 3) s = ReplaceWord(s, _userName, "<user>");
        s = Email().Replace(s, "<email>");
        s = Ipv4().Replace(s, m => IsLoopbackOrUnspecified(m.Value) ? m.Value : "<ip>");
        return s;
    }

    private static string? Normalize(string? value)
    {
        value = value?.Trim().TrimEnd('\\', '/');
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static string ReplaceIgnoreCase(string text, string find, string with)
        => text.Replace(find, with, StringComparison.OrdinalIgnoreCase);

    private static string ReplaceWord(string text, string word, string with)
        => Regex.Replace(text, $@"(?<![A-Za-z0-9_]){Regex.Escape(word)}(?![A-Za-z0-9_])", with, RegexOptions.IgnoreCase);

    private static bool IsLoopbackOrUnspecified(string ip)
        => ip.StartsWith("127.", StringComparison.Ordinal) || ip == "0.0.0.0";

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----.*?(-----END [A-Z ]*PRIVATE KEY-----|\z)", RegexOptions.Singleline)]
    private static partial Regex PrivateKeyBlock();

    [GeneratedRegex(@"(?<name>Authorization|Proxy-Authorization|Cookie|Set-Cookie)\s*:\s*[^\r\n]+", RegexOptions.IgnoreCase)]
    private static partial Regex AuthorizationHeader();

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.IgnoreCase)]
    private static partial Regex BearerToken();

    // Tokens recognisable by shape alone: GitHub (ghp_, gho_, ghs_, github_pat_), OpenAI/Anthropic-style
    // sk-..., Slack xox*-, AWS access key ids, and JWTs.
    [GeneratedRegex(@"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9_-]{20,}|xox[abprs]-[A-Za-z0-9-]{10,}|AKIA[0-9A-Z]{16}|eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,})\b")]
    private static partial Regex KnownTokenShape();

    // What mosh-server prints (MOSH CONNECT <port> <key>) and what mosh-client reads (MOSH_KEY=<key>), and the request
    // that takes one to the session server ("mosh":{"port":…,"addresses":[…],"key":"…"}).
    [GeneratedRegex(@"(?<before>MOSH[ _]CONNECT\s+\d+\s+|MOSH_KEY\s*[=:]\s*[""']?|""mosh""\s*:\s*\{[^{}]*""key""\s*:\s*"")[A-Za-z0-9+/]{8,}={0,2}", RegexOptions.IgnoreCase)]
    private static partial Regex MoshKey();

    // NAME=value or "name": "value" where the name says it is a secret. The value runs to the end of
    // the token, or to its closing quote; the quote is kept so a JSON document stays parseable.
    [GeneratedRegex(@"(?<name>[A-Za-z0-9_.-]*(?:token|secret|passw(?:or)?d|passphrase|api[_-]?key|private[_-]?key|credential|auth)[A-Za-z0-9_.-]*)(?<sep>[""']?\s*[=:]\s*)(?:(?<q>"")[^""\r\n]*""|(?<q>')[^'\r\n]*'|[^\s""',;&]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretAssignment();

    [GeneratedRegex(@"(?<scheme>[a-z][a-z0-9+.-]*://)[^/\s:@]+(?::[^/\s@]*)?@", RegexOptions.IgnoreCase)]
    private static partial Regex UrlCredentials();

    // Another user's home, or this one when it was not the process's own profile (a path in a log from
    // a remote host): /home/<name>/..., /Users/<name>/..., C:\Users\<name>\...
    [GeneratedRegex(@"(?<root>/home/|/Users/|[A-Za-z]:[\\/]+Users[\\/]+)[^/\\\s""']+", RegexOptions.IgnoreCase)]
    private static partial Regex HomeDirectory();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+")]
    private static partial Regex Email();

    [GeneratedRegex(@"\b(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)\b")]
    private static partial Regex Ipv4();
}
