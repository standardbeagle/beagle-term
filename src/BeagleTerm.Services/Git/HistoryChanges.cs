using System.Globalization;
using System.Text.RegularExpressions;

namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// One file in a commit's diff. <see cref="Parts"/> are its changes, in order; none for a file that only goes whole: a new,
/// deleted or binary one, or one that changed its kind.
/// </summary>
internal sealed record HistoryFileChange(string Path, string Header, IReadOnlyList<string> Parts, string Whole);

/// <summary>The changes of one commit, as git prints them, and a patch with some of them.</summary>
/// <remarks>
/// A diff is bytes: text here is Latin-1, one character a byte, so every encoding comes out as it went in. Reading and
/// writing goes through files (<c>--output</c>, <c>git apply &lt;file&gt;</c>), because a process's output is read as UTF-8.
/// </remarks>
internal static partial class HistoryChanges
{
    /// <summary>
    /// What a change is must not depend on the user's settings: a choice is kept by its place in this diff. No context, so
    /// that changes with even one line between them are two.
    /// </summary>
    public static readonly string[] DiffArguments =
    [
        "diff-tree", "-r", "-p", "-U0", "--binary", "--full-index", "--no-renames", "--no-ext-diff", "--no-textconv", "--no-color",
        "--diff-algorithm=myers", "--no-indent-heuristic", "--inter-hunk-context=0", "--submodule=short", "--ignore-submodules=none",
        "--src-prefix=a/", "--dst-prefix=b/",
    ];

    /// <summary>Patches without context. git would otherwise look at line ends and blanks the way the user set it up.</summary>
    public static readonly string[] ApplyArguments = ["apply", "--cached", "--unidiff-zero", "--whitespace=nowarn"];

    /// <param name="diff">The output of <see cref="DiffArguments"/>, as Latin-1.</param>
    /// <param name="paths">The files of the same diff in git's order, from <c>--name-only -z</c>.</param>
    /// <returns>Null when the two do not fit each other.</returns>
    public static IReadOnlyList<HistoryFileChange>? Read(string diff, IReadOnlyList<string> paths)
    {
        // Every line of a file's text starts with a blank, + or -, and a binary line has no blank: this is always a header.
        var files = new List<(string First, string Text)>();
        foreach (var text in FileStart().Split(diff).Where(t => t.Length > 0))
        {
            if (!text.StartsWith("diff --git ", StringComparison.Ordinal)) return null;
            var first = text[..(text.IndexOf('\n') + 1)];
            // A file that became a link is printed as one deleted and one new file of the same name.
            if (files.Count > 0 && files[^1].First == first) files[^1] = (first, files[^1].Text + text);
            else files.Add((first, text));
        }
        if (files.Count != paths.Count) return null;
        return [.. files.Select((f, i) =>
        {
            var parts = PartStart().Split(f.Text);
            var whole = parts.Length == 1 || WholeOnly().IsMatch(parts[0]) || FileStart().Count(f.Text) > 1;
            return new HistoryFileChange(paths[i], parts[0], whole ? [] : parts[1..], f.Text);
        })];
    }

    /// <summary>The choices together as one patch for the commit's parent, or null when one of them names what is not there.</summary>
    public static string? Patch(IReadOnlyList<HistoryFileChange> files, IReadOnlyList<HistoryChoice> choices)
    {
        var chosen = choices.ToLookup(c => c.Path, StringComparer.Ordinal);
        if (chosen.Count == 0 || chosen.Any(c => !files.Any(f => f.Path == c.Key))) return null;
        string?[] patches = [.. files.Where(f => chosen.Contains(f.Path)).Select(f =>
            Patch(f, chosen[f.Path].Any(c => c.Parts is null) ? null : [.. chosen[f.Path].SelectMany(c => c.Parts!)]))];
        return patches.Contains(null) ? null : string.Concat(patches);
    }

    /// <summary>The chosen changes of one file as a patch for the commit's parent, or null when it has no such change.</summary>
    /// <param name="chosen">Places in <see cref="HistoryFileChange.Parts"/>, or null for the whole file.</param>
    public static string? Patch(HistoryFileChange file, IReadOnlyCollection<int>? chosen)
    {
        if (chosen is null) return file.Whole;
        if (chosen.Count == 0 || chosen.Any(i => i < 0 || i >= file.Parts.Count)) return null;
        return file.Header + string.Concat(Renumbered(chosen.Distinct().Order().Select(i => file.Parts[i])));
    }

    /// <summary>
    /// git looks for a change at its new line. That line is wrong once an earlier change is left out, and without context git
    /// then writes the text on another line and reports nothing. So the new lines are counted again for what is chosen.
    /// </summary>
    private static IEnumerable<string> Renumbered(IEnumerable<string> parts)
    {
        var shift = 0;
        foreach (var part in parts)
        {
            var at = Lines().Match(part);
            int Number(int group, int missing) => at.Groups[group].Success ? int.Parse(at.Groups[group].ValueSpan, CultureInfo.InvariantCulture) : missing;
            var (from, removed, added) = (Number(1, 0), Number(2, 1), Number(4, 1));
            // Without lines on one side, git names the line before.
            var to = from + shift + (removed == 0 ? 1 : 0) - (added == 0 ? 1 : 0);
            yield return string.Create(CultureInfo.InvariantCulture, $"@@ -{from},{removed} +{to},{added} @@{part[at.Length..]}");
            shift += added - removed;
        }
    }

    [GeneratedRegex(@"^(?=diff --git )", RegexOptions.Multiline)]
    private static partial Regex FileStart();

    [GeneratedRegex(@"^(?=@@ -)", RegexOptions.Multiline)]
    private static partial Regex PartStart();

    [GeneratedRegex(@"^(new file mode|deleted file mode|GIT binary patch|Binary files )", RegexOptions.Multiline)]
    private static partial Regex WholeOnly();

    [GeneratedRegex(@"\A@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")]
    private static partial Regex Lines();
}
