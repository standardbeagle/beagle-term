using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// One file in a commit's diff. <see cref="Parts"/> are its changes, in order; none for a file that only goes whole: a new,
/// deleted or binary one, or one that changed its kind or its mode: no choice of lines could say where the mode goes.
/// </summary>
internal sealed record HistoryFileChange(string Path, string Header, IReadOnlyList<string> Parts, string Whole)
{
    /// <summary>The two texts it is the difference of, as "&lt;blob&gt;..&lt;blob&gt;".</summary>
    public string? Diff { get; init; }
}

/// <summary>What a commit or a changed file changes, to choose from, or why that cannot be listed (<see cref="HistoryPreviewRefusal"/>).</summary>
public sealed record HistoryCommitChanges(string? Refusal, IReadOnlyList<HistoryChangedFile> Files)
{
    /// <summary>For a file that is not committed: names the texts these are the changes of, for <see cref="HistoryUncommitted.Diff"/>.</summary>
    public string? Diff { get; init; }
}

/// <summary>A changed file. Without <see cref="Parts"/> it only goes whole. <see cref="Status"/> is git's letter.</summary>
public sealed record HistoryChangedFile(string Path, string Status, bool Binary, IReadOnlyList<HistoryChangedPart> Parts);

/// <summary>
/// One change: the line it is at after the commit, and its lines with - and +. <see cref="Text"/> is null when the commit is too
/// large to show all of it; the change can be chosen all the same.
/// </summary>
public sealed record HistoryChangedPart(int Line, int Removed, int Added, string? Text);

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
    public static readonly string[] ApplyArguments = ["apply", "--cached", "--unidiff-zero", "--whitespace=nowarn", "--no-ignore-whitespace"];

    /// <param name="diff">The output of <see cref="DiffArguments"/>, as Latin-1.</param>
    /// <param name="paths">The files of the same diff in git's order, from <c>--name-only -z</c>.</param>
    /// <returns>Null when the two do not fit each other.</returns>
    public static IReadOnlyList<HistoryFileChange>? Read(string diff, IReadOnlyList<string> paths)
    {
        // Names that are not UTF-8 read as the same one: a choice could then mean another file.
        if (paths.Any(p => p.Contains('\uFFFD'))) return null;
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
            var hasLines = parts.Length > 1 && !WholeOnly().IsMatch(parts[0]) && FileStart().Count(f.Text) == 1;
            return new HistoryFileChange(paths[i], parts[0], hasLines && !NewMode().IsMatch(parts[0]) ? parts[1..] : [],
                hasLines ? parts[0] + string.Concat(Renumbered(parts[1..])) : f.Text);
        })];
    }

    /// <summary>The changes for a person to read, with their texts up to <paramref name="maxText"/> characters.</summary>
    public static IReadOnlyList<HistoryChangedFile> Shown(IReadOnlyList<HistoryFileChange> files, int maxText)
    {
        var left = maxText;
        HistoryChangedPart Part(string part)
        {
            var at = Lines().Match(part);
            int Number(int group) => at.Groups[group].Success ? int.Parse(at.Groups[group].ValueSpan, CultureInfo.InvariantCulture) : 1;
            var text = part[(part.IndexOf('\n') + 1)..];
            var fits = text.Length <= left;
            if (fits) left -= text.Length;
            // Without lines of its own after the commit, git names the line before.
            return new(Number(3) + (Number(4) == 0 ? 1 : 0), Number(2), Number(4), fits ? Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(text)) : null);
        }
        return [.. files.Select(f => new HistoryChangedFile(f.Path, FileStart().Count(f.Whole) > 1 ? "T"
            : Kind().Match(f.Header) is { Success: true } kind ? kind.Groups[1].Value == "new" ? "A" : "D" : "M",
            BinaryStart().IsMatch(f.Header), [.. f.Parts.Select(Part)]))];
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
    /// git looks for a change at its new line, and without context it takes the first place that fits and reports nothing. That
    /// line is wrong once an earlier change is left out, so the new lines are counted again for what is chosen. For a change that
    /// only removes lines a diff names the line before, where a line that looks the same can be: here it is always the line itself.
    /// </summary>
    private static IEnumerable<string> Renumbered(IEnumerable<string> parts)
    {
        var shift = 0;
        foreach (var part in parts)
        {
            var at = Lines().Match(part);
            int Number(int group, int missing) => at.Groups[group].Success ? int.Parse(at.Groups[group].ValueSpan, CultureInfo.InvariantCulture) : missing;
            var (from, removed, added) = (Number(1, 0), Number(2, 1), Number(4, 1));
            // A change that only adds is after the line it names.
            var to = from + shift + (removed == 0 ? 1 : 0);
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

    [GeneratedRegex(@"^(new|deleted) file mode", RegexOptions.Multiline)]
    private static partial Regex Kind();

    [GeneratedRegex(@"^(GIT binary patch|Binary files )", RegexOptions.Multiline)]
    private static partial Regex BinaryStart();

    [GeneratedRegex(@"^old mode ", RegexOptions.Multiline)]
    private static partial Regex NewMode();

    [GeneratedRegex(@"\A@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")]
    private static partial Regex Lines();
}
