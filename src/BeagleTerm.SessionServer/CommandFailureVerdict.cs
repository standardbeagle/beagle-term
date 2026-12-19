namespace BeagleTerm.SessionServer;

/// <summary>
/// The ONE decision behind the command bar's failed state: "the last command run from this bar failed", and, most
/// specifically, "it meant to change folder and the shell did not move". A <c>cd</c> to a path that is not there left
/// the session where it was with only an error block in the transcript, and a user who missed it started the next
/// program — an agent, a build — in the wrong project. The daemon decides it (it holds the command, the folder before
/// and after, and how the command ended) and reports the fact on <c>sm.complete</c> as <c>commandFailure</c>; the
/// window only draws it.
///
/// <para>A command FAILED when it ended with a nonzero exit or reported an error while it ran — a test run whose
/// tests failed included (the run delivered a verdict, and for this bar that is a failed command). Cancelled or
/// abandoned is never a failure: the user stopped it and knows.</para>
///
/// <para>A failed command is a FAILED FOLDER CHANGE when also:</para>
/// <list type="bullet">
/// <item>the line runs a folder-changing command (<see cref="IsFolderChange"/>) — <c>cd</c>, <c>chdir</c>,
/// <c>Set-Location</c> / <c>sl</c>, <c>pushd</c> / <c>Push-Location</c>, <c>popd</c> / <c>Pop-Location</c> —
/// as any statement of it (<c>cd ../x &amp;&amp; claude</c> counts);</item>
/// <item>the folder is the one it started in. A line that moved and then failed (<c>cd a; cd nope</c>) is not
/// "still in" anywhere the user did not see go by; it is reported as a plain failure.</item>
/// </list>
/// <para>
/// The wire carries no command text (secrets SPEC: <c>sm.complete</c> carries none): a folder change names its verb,
/// from the fixed list above; a plain failure carries its exit code, and the window names the command from the block it
/// already shows.
/// </para>
/// </summary>
internal static class CommandFailureVerdict
{
    private static readonly HashSet<string> Verbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "cd", "chdir", "sl", "Set-Location", "pushd", "Push-Location", "popd", "Pop-Location"
    };

    /// <summary>
    /// The folder-changing command a line runs, as typed (<c>cd</c>, <c>Set-Location</c>, …), or null. Each statement
    /// of the line is looked at — split on <c>;</c>, <c>&amp;&amp;</c>, <c>||</c>, <c>|</c> and newlines outside quotes —
    /// by its first word, with a leading <c>&amp;</c> or <c>builtin</c> skipped and a path prefix ignored.
    /// </summary>
    public static string? IsFolderChange(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        foreach (var statement in Statements(command))
        {
            var word = FirstWord(statement);
            if (word is not null && Verbs.Contains(word)) return word;
        }
        return null;
    }

    /// <summary>
    /// What <c>sm.complete</c> carries as <c>commandFailure</c>, or null when the command did not fail:
    /// <c>{ kind: "folder-change", command, cwd, exitCode }</c> for a failed folder change that left the shell in
    /// <paramref name="cwdAfter"/>, else <c>{ kind: "failed", exitCode }</c>.
    /// </summary>
    public static object? Judge(string? command, string? cwdBefore, string? cwdAfter, int exitCode,
        bool errorReported, bool cancelled, bool abandoned)
    {
        if (cancelled || abandoned) return null;
        if (exitCode == 0 && !errorReported) return null;
        if (FailedFolderChange(command, cwdBefore, cwdAfter, exitCode, errorReported, cancelled, abandoned) is { } verb)
            return new { kind = "folder-change", command = verb, cwd = cwdAfter, exitCode };
        return new { kind = "failed", exitCode };
    }

    /// <summary>
    /// The verb of a failed folder change that left the shell in <paramref name="cwdAfter"/> (the "folder-change"
    /// case of <see cref="Judge"/>), or null for anything else. <see cref="LaunchAfterFailedCd"/> keeps it so the next
    /// program started from the bar is confirmed first.
    /// </summary>
    public static string? FailedFolderChange(string? command, string? cwdBefore, string? cwdAfter, int exitCode,
        bool errorReported, bool cancelled, bool abandoned)
    {
        if (cancelled || abandoned) return null;
        if (exitCode == 0 && !errorReported) return null;
        return IsFolderChange(command) is { } verb
            && !string.IsNullOrEmpty(cwdBefore) && !string.IsNullOrEmpty(cwdAfter) && SameFolder(cwdBefore, cwdAfter)
            ? verb : null;
    }

    internal static bool SameFolder(string a, string b)
    {
        static string Trim(string p)
        {
            var t = p.TrimEnd('/', '\\');
            return t.Length > 0 ? t : p;
        }
        // A Windows path's case does not name another folder; a Unix one's does.
        var looksWindows = a.Length >= 2 && a[1] == ':' || a.Contains('\\');
        return string.Equals(Trim(a), Trim(b), looksWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static IEnumerable<string> Statements(string line)
    {
        var start = 0;
        char quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }
            switch (c)
            {
                case '\'' or '"':
                    quote = c;
                    break;
                case ';' or '\n' or '\r':
                    yield return line[start..i];
                    start = i + 1;
                    break;
                case '|' or '&':
                    // `&&`, `||`, `|` separate statements; a lone `&` is the call operator (or background), which the
                    // first-word reader skips.
                    if (c == '|' || i + 1 < line.Length && line[i + 1] == '&')
                    {
                        yield return line[start..i];
                        if (i + 1 < line.Length && line[i + 1] == c) i++;
                        start = i + 1;
                    }
                    break;
            }
        }
        yield return line[start..];
    }

    private static string? FirstWord(string statement)
    {
        var s = statement.TrimStart();
        while (true)
        {
            if (s.StartsWith('&')) { s = s[1..].TrimStart(); continue; }
            if (s.StartsWith('(') || s.StartsWith('{')) { s = s[1..].TrimStart(); continue; }
            var end = 0;
            while (end < s.Length && !char.IsWhiteSpace(s[end]) && s[end] is not ('(' or ')' or '{' or '}')) end++;
            if (end == 0) return null;
            var word = s[..end].Trim('"', '\'');
            if (word.Equals("builtin", StringComparison.Ordinal) || word.Equals("command", StringComparison.Ordinal))
            {
                s = s[end..].TrimStart();
                continue;
            }
            var slash = word.LastIndexOfAny(['/', '\\']);
            // `Microsoft.PowerShell.Management\Set-Location` names the cmdlet; a path to a program named cd does not
            // exist in practice, so the same rule serves both.
            return slash >= 0 ? word[(slash + 1)..] : word;
        }
    }
}
