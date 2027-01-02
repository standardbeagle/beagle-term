using System.Globalization;

namespace BeagleTerm.PowerShell.Git;

/// <summary>Where a repository keeps what the history services look at. None of it moves while an operation runs.</summary>
/// <param name="GitDir">Of this worktree: a rebase or merge under way is noted here.</param>
/// <param name="Common">What all worktrees of the repository share.</param>
/// <param name="Top">The top folder of the worktree.</param>
internal sealed record HistoryPlace(string GitDir, string Common, string Objects, string Hooks, string Top)
{
    /// <summary>What <c>git rev-parse</c> answers the members with, in their order.</summary>
    internal static readonly string[] Questions =
        ["--path-format=absolute", "--absolute-git-dir", "--git-common-dir", "--git-path", "objects", "--git-path", "hooks", "--show-toplevel"];

    /// <summary>The place, and what git said after it; null when git did not say all of it.</summary>
    internal static (HistoryPlace Place, string[] Answers)? Read(string answer) =>
        answer.Split('\n').Select(l => l.TrimEnd('\r')).ToArray() is [{ Length: > 0 } gitDir, var common, var objects, var hooks, { Length: > 0 } top, .. var rest]
            ? (new(gitDir, common, objects, hooks, top), [.. rest.Where(l => l.Length > 0)]) : null;

    /// <summary>Looks at the disk each time: somebody can begin a rebase at any moment.</summary>
    internal bool OperationInProgress() => OperationInProgress(GitDir);

    internal static bool OperationInProgress(string gitDir) =>
        Directory.Exists(Path.Combine(gitDir, "rebase-merge")) || Directory.Exists(Path.Combine(gitDir, "rebase-apply"))
        || File.Exists(Path.Combine(gitDir, "MERGE_HEAD")) || File.Exists(Path.Combine(gitDir, "CHERRY_PICK_HEAD"))
        || File.Exists(Path.Combine(gitDir, "REVERT_HEAD"));

    /// <summary>False only when the repository has one worktree.</summary>
    internal bool HasOtherWorktrees() => Directory.Exists(Path.Combine(Common, "worktrees"));

    /// <summary>A file, whether git may run it or not. Git for Windows also takes one that ends in .exe.</summary>
    internal bool HasHook(string name) => File.Exists(Path.Combine(Hooks, name)) || File.Exists(Path.Combine(Hooks, name + ".exe"));
}

/// <param name="Elsewhere">A worktree is on it that is not this one.</param>
internal sealed record HistoryRef(string Name, string Hash, bool PointsToAnother, bool Elsewhere);

/// <summary>The refs of a repository at one moment, and the branch HEAD is on.</summary>
internal sealed class HistoryRefs
{
    internal const string Heads = "refs/heads/", Remotes = "refs/remotes/", StashRef = "refs/stash";
    private const char Field = '\x1f';
    /// <summary>Nothing that git would read a commit for: it answers for no ref as soon as one commit is missing.</summary>
    internal const string Format = "--format=%(objectname)%1f%(refname)%1f%(symref)%1f%(worktreepath)%1f%(HEAD)";

    private readonly Dictionary<string, HistoryRef> _all = new(StringComparer.Ordinal);

    internal HistoryRefs(string listed)
    {
        foreach (var line in listed.Split('\n'))
        {
            if (line.TrimEnd('\r').Split(Field) is not [var hash, var name, var symref, var worktree, var head]) continue;
            var here = head == "*";
            _all[name] = new(name, hash, symref.Length > 0, !here && worktree.Length > 0);
            if (here && name.StartsWith(Heads, StringComparison.Ordinal)) Branch = name[Heads.Length..];
        }
    }

    /// <summary>Null when HEAD is on none.</summary>
    internal string? Branch { get; }

    /// <summary>The commit a ref names, or null when there is none.</summary>
    internal string? At(string name) => _all.GetValueOrDefault(name)?.Hash;
    internal HistoryRef? Find(string name) => _all.GetValueOrDefault(name);
    /// <summary>In the order git lists them, which is by name.</summary>
    internal IEnumerable<HistoryRef> Below(string prefix) => _all.Values.Where(r => r.Name.StartsWith(prefix, StringComparison.Ordinal));

    /// <summary>Without <paramref name="current"/>, and without one that only points to another branch: it goes where that one goes.</summary>
    internal List<HistoryBranchAt> OtherBranches(string? current) =>
        [.. Below(Heads).Where(r => r.Name != Heads + current && !r.PointsToAnother)
            .Select(r => new HistoryBranchAt(r.Name[Heads.Length..], r.Hash, r.Elsewhere || r.Name == Heads + Branch))];
}

/// <summary>What the user's git settings say of a change of history.</summary>
internal sealed record HistorySettings(bool IgnoresCase, bool Signs, bool BitOnDisk, bool HooksInSettings, bool CopiesNotes)
{
    /// <summary>For <c>git config --get-regexp</c>, which writes section and key in lower case.</summary>
    internal const string Names = @"^(core\.(ignorecase|filemode)|commit\.gpgsign|hook\..*|notes\.rewriteref)$";

    /// <param name="listed">What <c>git config -z --get-regexp</c> wrote: "key, line feed, value" each; without a value the key alone.</param>
    internal static HistorySettings Read(string listed)
    {
        var last = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var entry in listed.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            last[entry.Split('\n')[0]] = entry.IndexOf('\n') is var at && at >= 0 ? entry[(at + 1)..] : null;
        bool Is(string name, bool unset) => last.TryGetValue(name, out var value) ? IsTrue(value) : unset;
        return new(Is("core.ignorecase", false), Is("commit.gpgsign", false), Is("core.filemode", true),
            last.Keys.Any(k => k.StartsWith("hook.", StringComparison.Ordinal)),
            last.ContainsKey("notes.rewriteref") || Environment.GetEnvironmentVariable("GIT_NOTES_REWRITE_REF") is not null);
    }

    /// <summary>As git reads a yes or no: a key without a value is a yes.</summary>
    private static bool IsTrue(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "true" or "yes" or "on" => true,
        var number => long.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n != 0,
    };
}
