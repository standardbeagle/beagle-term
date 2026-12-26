namespace BeagleTerm.PowerShell.Git;

/// <summary>One side of a file in conflict, as git names it: its mode and its object.</summary>
internal sealed record HistorySide(string Mode, string Hash)
{
    /// <summary>A file with lines in it, not a link or a submodule.</summary>
    public bool IsFile => Mode.StartsWith("100", StringComparison.Ordinal);
}

/// <summary>
/// A file git could not merge. <see cref="Below"/> is the file as the result has it so far, <see cref="Commit"/> the one
/// of the commit being placed on it, <see cref="Base"/> what both started from. Null: that side does not have the file.
/// </summary>
internal sealed record HistoryConflict(string Path, HistorySide? Base, HistorySide? Below, HistorySide? Commit)
{
    /// <summary>
    /// False when git ties the question to other paths, and choosing a side would answer half of it or keep something nobody
    /// wrote. A file renamed two ways has one side at each path. A file where the other side has a folder is at a path git
    /// made up. Two files renamed to one name have a side that is itself a merge, with git's marks in it.
    /// </summary>
    public bool CanAnswer { get; init; }

    /// <summary>With <see cref="CanAnswer"/>, from the objects the files so far and the commit really have at this path.</summary>
    public HistoryConflict Checked(string? below, string? commit)
    {
        var (same, sameCommit) = (Below is not null && Below.Hash == below, Commit is not null && Commit.Hash == commit);
        return this with
        {
            // A path that is not UTF-8 arrives changed: the answer would go to another file.
            CanAnswer = !Path.Contains('\uFFFD') && (Base, Below, Commit) switch
            {
                (null, not null, not null) => same && sameCommit,
                // Renamed on one side, the file is at this path on that side only.
                (not null, not null, not null) => same || sameCommit,
                (not null, not null, null) => same,
                (not null, null, not null) => sameCommit,
                _ => false,
            },
        };
    }

    /// <summary>The files in conflict from the "mode object stage, tab, path" entries of <c>merge-tree</c>; null when one is not that.</summary>
    public static IReadOnlyList<HistoryConflict>? Read(IEnumerable<string> entries)
    {
        var found = new List<HistoryConflict>();
        foreach (var entry in entries)
        {
            var tab = entry.IndexOf('\t', StringComparison.Ordinal);
            if (tab < 0 || entry[..tab].Split(' ') is not [var mode, var hash, var stage]) return null;
            var path = entry[(tab + 1)..];
            var at = found.FindIndex(c => c.Path == path);
            if (at < 0) { at = found.Count; found.Add(new(path, null, null, null)); }
            var side = new HistorySide(mode, hash);
            switch (stage)
            {
                case "1": found[at] = found[at] with { Base = side }; break;
                case "2": found[at] = found[at] with { Below = side }; break;
                case "3": found[at] = found[at] with { Commit = side }; break;
                default: return null;
            }
        }
        return found;
    }

    /// <summary>What the answer puts at the path: a side, null for no file, or a side whose object is still to be written.</summary>
    public HistorySide? Chosen(HistoryAnswer answer) => answer.Take switch
    {
        HistoryAnswer.Below => Below,
        HistoryAnswer.Commit => Commit,
        // The mode merges by git's own rule: the side that changed it wins.
        _ => new HistorySide((Below!.Mode == Base?.Mode ? Commit! : Below).Mode, ""),
    };
}

/// <summary>
/// The user's answer to one conflict. It belongs to the file and the exact three texts it was given for: once one of them
/// differs, it is another question and is asked again. <see cref="Text"/> is the whole file, for <see cref="Written"/>.
/// </summary>
/// <param name="Remember">What Apply does with it: true keeps it for the next time, false forgets the one that was kept.</param>
public sealed record HistoryAnswer(string Path, string? Base, string? BelowHash, string? CommitHash, string Take, string? Text = null, bool? Remember = null)
{
    public const string Below = "below";
    public const string Commit = "commit";
    public const string Written = "text";
    /// <summary>No answer: the user wants the question, though there is a remembered answer to it.</summary>
    public const string Ask = "ask";

    /// <summary>When it was remembered. Null for one that the draft itself has.</summary>
    public DateTimeOffset? RememberedAt { get; init; }

    internal static HistoryAnswer AskFor(HistoryConflict c) => new(c.Path, c.Base?.Hash, c.Below?.Hash, c.Commit?.Hash, Ask);

    internal bool IsFor(HistoryConflict c) =>
        Path == c.Path && Base == c.Base?.Hash && BelowHash == c.Below?.Hash && CommitHash == c.Commit?.Hash;

    internal bool Fits(HistoryConflict c) =>
        c.CanAnswer && IsFor(c)
        && (Take is Below or Commit || (Take == Written && Text is not null && c is { Below.IsFile: true, Commit.IsFile: true }));
}

/// <summary>The remembered answer to exactly the question <paramref name="question"/> names, in this repository; null when there is none.</summary>
/// <param name="repository"><see cref="GitHistoryPreviewService.RepositoryOf"/>.</param>
public delegate HistoryAnswer? HistoryRemembered(string repository, HistoryAnswer question);

/// <summary>
/// An open conflict with what the view needs to ask about it. <see cref="Merged"/> is the file with git's marks around each
/// place, or null when only a side can be chosen: one of them is deleted, not text, or too long.
/// </summary>
public sealed record HistoryQuestion(
    string Path, string? Base, string? BelowHash, string? CommitHash, bool CanAnswer, string? Merged = null)
{
    /// <summary>There is a remembered answer, and the user wanted the question all the same.</summary>
    public bool Remembered { get; init; }
}
