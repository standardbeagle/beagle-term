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
        var parts = new List<string>();
        if (tried.Count > 0) parts.Add("tried: " + string.Join(", ", tried.Distinct()));
        if (rejected.Count > 0) parts.Add("not offered by the server: " + string.Join(", ", rejected.Distinct()));
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }
}
