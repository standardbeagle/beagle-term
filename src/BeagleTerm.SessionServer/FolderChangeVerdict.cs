namespace BeagleTerm.SessionServer;

/// <summary>
/// The ONE decision "this command meant to change folder, and the shell did not move": a <c>cd</c> to a path that
/// is not there leaves the session where it was, and the only sign used to be an error block in the transcript.
/// A user who misses it starts the next program — an agent, a build — in the wrong project. The daemon decides it
/// (it holds the command, the folder before and after, and how the command ended) and reports the fact on
/// <c>sm.complete</c> as <c>folderChange</c>; the window only draws it on the command bar.
///
/// <para>A failed folder change is all three of:</para>
/// <list type="bullet">
/// <item>the line runs a folder-changing command (<see cref="IsFolderChange"/>) — <c>cd</c>, <c>chdir</c>,
/// <c>Set-Location</c> / <c>sl</c>, <c>pushd</c> / <c>Push-Location</c>, <c>popd</c> / <c>Pop-Location</c> —
/// as any statement of it (<c>cd ../x &amp;&amp; claude</c> counts);</item>
/// <item>the command failed: a nonzero exit, or an error reported while it ran (PowerShell's <c>Set-Location</c>
/// writes one; ps-bash's <c>cd</c> sets exit 1);</item>
/// <item>the folder is the one it started in. A line that moved and then failed (<c>cd a; cd nope</c>) is not
/// "still in" anywhere the user did not see go by, and saying so would be wrong.</item>
/// </list>
/// <para>
/// A cancelled or abandoned command is never one: the user stopped it and knows. A successful <c>cd</c> to the folder
/// the shell is already in (<c>cd .</c>) does not move it either, which is why a failure signal is required rather
/// than "the folder did not change" alone.
/// </para>
/// </summary>
internal static class FolderChangeVerdict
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
    /// What <c>sm.complete</c> carries as <c>folderChange</c>: <c>{ failed: true, command, cwd }</c> when the command
    /// was a folder change that failed and left the shell in <paramref name="cwdAfter"/>, else null (nothing to show).
    /// </summary>
    public static object? Judge(string? command, string? cwdBefore, string? cwdAfter, int exitCode,
        bool errorReported, bool cancelled, bool abandoned)
    {
        if (cancelled || abandoned) return null;
        if (string.IsNullOrEmpty(cwdBefore) || string.IsNullOrEmpty(cwdAfter)) return null;
        if (exitCode == 0 && !errorReported) return null;
        if (IsFolderChange(command) is not { } verb) return null;
        if (!SameFolder(cwdBefore, cwdAfter)) return null;
        return new { failed = true, command = verb, cwd = cwdAfter };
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
