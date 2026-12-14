using System.Text.RegularExpressions;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// What Tmds.Ssh says about a failed login: "These methods failed: password. No methods were
/// skipped. These methods were rejected: publickey." Failed = offered and refused; rejected = the
/// server does not accept that method at all. Tmds.Ssh 0.19 puts this only in the exception
/// text, so it is read from there, and only the standard method names are passed on - nothing
/// else in that text reaches a client.
/// </summary>
internal static partial class SshAuthOutcome
{
    private static readonly HashSet<string> KnownMethods =
        ["password", "publickey", "keyboard-interactive", "gssapi-with-mic", "hostbased", "none"];

    [GeneratedRegex(@"These methods (failed|were rejected): ([^.\r\n]+)(?:\.|$)", RegexOptions.CultureInvariant)]
    private static partial Regex Listed();

    /// <summary>"tried: password; not offered by the server: publickey", or null when the text has no such lists.</summary>
    internal static string? Describe(Exception ex)
    {
        var (tried, rejected) = Read(ex);
        var parts = new List<string>();
        if (tried.Count > 0) parts.Add("tried: " + string.Join(", ", tried));
        if (rejected.Count > 0) parts.Add("not offered by the server: " + string.Join(", ", rejected));
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    /// <summary>
    /// <see cref="Describe"/> followed by what to do about it, in plain words: the hint a failed login
    /// carries to the user. "authentication failed (tried: password, none)" told someone who had
    /// just typed an address what happened and not what to change.
    /// </summary>
    internal static string? DescribeWithAdvice(Exception ex)
    {
        var described = Describe(ex);
        if (described is null) return null;
        var (tried, rejected) = Read(ex);
        return Advise(tried, rejected) is { } advice ? $"{described}; {advice}" : described;
    }

    /// <summary>
    /// The advice for what was tried and what the server does not offer. Fixed phrases only: the
    /// method names are the allowlisted ones <see cref="Read"/> kept, and nothing else is used.
    /// </summary>
    internal static string? Advise(IReadOnlyCollection<string> tried, IReadOnlyCollection<string> rejected)
    {
        bool triedPassword = tried.Contains("password") || tried.Contains("keyboard-interactive");
        bool triedKey = tried.Contains("publickey");
        // No password-like method left: password refused outright and keyboard-interactive not in play.
        bool passwordUnavailable = rejected.Contains("password") && !tried.Contains("keyboard-interactive");
        bool keyUnavailable = rejected.Contains("publickey");

        if (passwordUnavailable && !keyUnavailable)
            return triedKey
                ? "this server accepts only key login, and none of your keys was accepted: add your public key to ~/.ssh/authorized_keys on the host, or use a key it already trusts"
                : "this server accepts only key login, and no key was offered: load a key into your SSH agent, or set up key login for this host";
        if (triedPassword)
            return "the server refused the password: check the user name and the password";
        if (triedKey && !keyUnavailable)
            return "none of your keys was accepted: connect with a password, or add your public key to ~/.ssh/authorized_keys on the host";
        if (keyUnavailable)
            return "this server does not take key login: connect with a password";
        return null;
    }

    private static (List<string> Tried, List<string> Rejected) Read(Exception ex)
    {
        var tried = new List<string>();
        var rejected = new List<string>();
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            foreach (Match m in Listed().Matches(e.Message))
            {
                var names = m.Groups[2].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Where(KnownMethods.Contains);
                (m.Groups[1].Value == "failed" ? tried : rejected).AddRange(names);
            }
        }
        return (tried.Distinct().ToList(), rejected.Distinct().ToList());
    }
}
