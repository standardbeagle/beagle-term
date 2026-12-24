using System.Text;
using BeagleTerm.SessionServer.Backlog;

namespace BeagleTerm.SessionServer;

/// <summary>What a thread changed: how many files, and the first of their names.</summary>
internal sealed record ChatThreadChanges(int Count, IReadOnlyList<string> Names);

/// <summary>
/// Reads what a thread did in its own copy of the project: everything that differs from the commit it started at,
/// committed or not, new files included. Reads only; the user's index and branches are not touched.
/// </summary>
internal static class ChatThreadGit
{
    internal const int MaxNames = 20;
    internal const int MaxNewFilesShown = 50;
    internal const int MaxDiffChars = 1 << 20;

    /// <summary>The changed files, or null when the folder is gone or git cannot say.</summary>
    public static async Task<ChatThreadChanges?> ChangesAsync(string root, string baseSha, CancellationToken ct = default)
    {
        if (!Directory.Exists(root)) return null;
        var tracked = await GitBacklogWorktrees.GitAsync(root,
            ["diff", "--name-only", "--no-ext-diff", "-z", baseSha, "--"], ct).ConfigureAwait(false);
        if (tracked.ExitCode != 0 || await NewFilesAsync(root, ct).ConfigureAwait(false) is not { } added) return null;
        var names = Split(tracked.Stdout).Concat(added).Distinct(StringComparer.Ordinal).ToList();
        return new ChatThreadChanges(names.Count, names.Take(MaxNames).ToList());
    }

    /// <summary>
    /// The change as one diff, or null when the folder is gone or git cannot say. <c>Truncated</c>: it is longer than this
    /// shows, or has more new files than this reads.
    /// </summary>
    public static async Task<(string Diff, bool Truncated)?> DiffAsync(string root, string baseSha, CancellationToken ct = default)
    {
        if (!Directory.Exists(root)) return null;
        var tracked = await GitBacklogWorktrees.GitAsync(root,
            ["diff", "--no-ext-diff", "--no-textconv", "--no-color", "-M", baseSha, "--"], ct).ConfigureAwait(false);
        // Cut at the output limit, git may have been ended: what it wrote is still the start of the change.
        if ((tracked.ExitCode != 0 && !tracked.Truncated) || await NewFilesAsync(root, ct).ConfigureAwait(false) is not { } added) return null;
        var diff = new StringBuilder(Whole(tracked.Stdout, tracked.Truncated));
        var truncated = tracked.Truncated || added.Count > MaxNewFilesShown;
        foreach (var file in added.Take(MaxNewFilesShown))
        {
            if (diff.Length >= MaxDiffChars) break;
            // Exit 1 is "they differ", which a new file always does.
            var one = await GitBacklogWorktrees.GitAsync(root,
                ["diff", "--no-index", "--no-ext-diff", "--no-textconv", "--no-color", "--", "/dev/null", file], ct).ConfigureAwait(false);
            diff.Append(Whole(one.Stdout, one.Truncated));
            truncated |= one.Truncated;
        }
        if (diff.Length <= MaxDiffChars) return (diff.ToString(), truncated);
        return (Whole(diff.ToString(0, MaxDiffChars), cut: true), true);
    }

    /// <summary>Output that was cut, up to its last whole line: half a line would read as a change nobody made.</summary>
    private static string Whole(string text, bool cut) => cut ? text[..(text.LastIndexOf('\n') + 1)] : text;

    private static async Task<List<string>?> NewFilesAsync(string root, CancellationToken ct)
    {
        var added = await GitBacklogWorktrees.GitAsync(root, ["ls-files", "--others", "--exclude-standard", "-z"], ct).ConfigureAwait(false);
        return added.ExitCode == 0 ? [.. Split(added.Stdout)] : null;
    }

    private static string[] Split(string names) => names.Split('\0', StringSplitOptions.RemoveEmptyEntries);
}
