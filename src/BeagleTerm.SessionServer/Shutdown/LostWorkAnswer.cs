using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// What a window is told about work an earlier server had (<c>continuable</c>): the one place where the two files are
/// answered from. The shutdown ledger says what a stop or a replace cut off; the restart record says what the computer took
/// with it. Never both for one terminal (<see cref="RestartRecord.Peek"/>).
/// <para>
/// After a restart of the computer a shell opens again by itself, in the folder it was in. A command never does: it is told,
/// with what it takes to run it again at a press.
/// </para>
/// </summary>
internal static class LostWorkAnswer
{
    /// <summary>
    /// Whether shells open again by themselves after a restart of the computer. The user's answer (decision 7 of
    /// docs/design/windows-local-persistence.md); a setting would be read here.
    /// </summary>
    internal const bool ShellsReopen = true;

    /// <summary>A folder on a share that is not there can hold a look at it for a minute.</summary>
    private static readonly TimeSpan FolderWait = TimeSpan.FromSeconds(2);

    internal static object? For(string id, ShutdownLedger? ledger, RestartRecord? record) => For([id], ledger, record)?.GetValueOrDefault(id);

    internal static Dictionary<string, object>? For(JsonElement? asked, ShutdownLedger? ledger, RestartRecord? record) =>
        ShutdownLedger.Asked(asked) is { } ids ? For(ids, ledger, record) : null;

    internal static Dictionary<string, object>? For(IReadOnlyList<string> ids, ShutdownLedger? ledger, RestartRecord? record)
    {
        var answers = ledger?.Wire(ids) ?? new(StringComparer.Ordinal);
        var lost = new Dictionary<string, LostWork>(StringComparer.Ordinal);
        foreach (var id in ids)
            // A chat has no folder and no shell: it comes back as its conversation.
            if (record?.Peek(id) is { EndedEverything: true, Entry.Started: not null } work) lost[id] = work;
        var folders = LookAt(lost.Values.Where(w => w.Entry.Shell).Select(w => w.Entry.Folder));
        foreach (var (id, work) in lost) answers[id] = Wire(work, folders);
        return answers.Count > 0 ? answers : null;
    }

    private static object Wire(LostWork work, IReadOnlyDictionary<string, string> folders)
    {
        var e = work.Entry;
        var folder = e.Folder is null ? "unknown" : folders.GetValueOrDefault(e.Folder, "there");
        return new
        {
            restart = ShellsReopen && e.Shell && folder == "there",
            @continue = false,
            ready = false,
            why = "computer-restarted",
            cwd = e.Folder,
            gone = new
            {
                cause = work.Cause,
                at = work.RestartedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                shell = e.Shell,
                folder = e.Shell ? folder : null,
                program = e.Running is { } r ? new { name = r.Program, line = LineFor(e.Started?.Program, r.Argv) } : null,
            },
        };
    }

    /// <summary>Each folder: <c>there</c>, <c>gone</c>, or <c>unreachable</c> (its drive or share is not there, or does not answer).</summary>
    private static Dictionary<string, string> LookAt(IEnumerable<string?> folders)
    {
        var looks = folders.OfType<string>().Distinct(StringComparer.Ordinal).ToDictionary(f => f, f => Task.Run(() =>
            Directory.Exists(f) ? "there" : Path.GetPathRoot(f) is { Length: > 0 } root && Directory.Exists(root) ? "gone" : "unreachable"), StringComparer.Ordinal);
        Task.WaitAll([.. looks.Values], FolderWait);
        return looks.ToDictionary(l => l.Key, l => l.Value.IsCompletedSuccessfully ? l.Value.Result : "unreachable", StringComparer.Ordinal);
    }

    /// <summary>
    /// The line that runs <paramref name="argv"/> when typed into <paramref name="shell"/>, or null when it was withheld or that
    /// shell has no safe way to write it.
    /// </summary>
    internal static string? LineFor(string? shell, IReadOnlyList<string>? argv)
    {
        if (argv is null) return null;
        switch (ActivityClassifier.ProgramName(shell)?.TrimStart('-').ToLowerInvariant())
        {
            case "cmd":
                // cmd expands %x% and !x! inside quotes too, and has no quoting that stops it.
                if (argv.Any(a => a.Length == 0 || a.AsSpan().IndexOfAny("\"%!^&|<>") >= 0)) return null;
                return string.Join(' ', argv.Select(a => a.Any(c => char.IsWhiteSpace(c) || c is '(' or ')' or ';' or ',' or '=') ? $"\"{a}\"" : a));
            case "pwsh" or "powershell":
                var line = ShellAgentResume.CommandLine(argv, shell);
                // A quoted word at the start is a text there, not a program.
                return line[0] == '\'' ? "& " + line : line;
            default:
                return ShellAgentResume.CommandLine(argv, shell);
        }
    }
}
