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
    /// False when git ties the question to other paths, as for a file renamed two ways: there each path has one side only,
    /// and choosing it would answer half a question.
    /// </summary>
    public bool CanAnswer => new[] { Base, Below, Commit }.Count(s => s is not null) >= 2;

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
public sealed record HistoryAnswer(string Path, string? Base, string? BelowHash, string? CommitHash, string Take, string? Text = null)
{
    public const string Below = "below";
    public const string Commit = "commit";
    public const string Written = "text";

    internal bool Fits(HistoryConflict c) =>
        c.CanAnswer && Path == c.Path && Base == c.Base?.Hash && BelowHash == c.Below?.Hash && CommitHash == c.Commit?.Hash
        && (Take is Below or Commit || (Take == Written && Text is not null && c is { Below.IsFile: true, Commit.IsFile: true }));
}

/// <summary>
/// An open conflict with what the view needs to ask about it. The texts are here because one of them may exist only in the
/// folder this preview worked in. A text is null when that side has no file, or when <see cref="CanWrite"/> is false:
/// not text, or too long, so only a side can be chosen.
/// </summary>
public sealed record HistoryQuestion(
    string Path, string? Base, string? BelowHash, string? CommitHash, bool CanAnswer, bool CanWrite,
    string? BaseText = null, string? BelowText = null, string? CommitText = null, string? Merged = null);
