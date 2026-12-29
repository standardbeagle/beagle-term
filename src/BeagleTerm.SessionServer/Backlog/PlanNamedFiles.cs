using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.Secrets;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The files outside the repository that a task names by path, read for the planner, which may open none of them (docs/design/backlog/READY.md).
/// A task can come from a tracker, so only documents are read: no path in one brings a key or a settings file to a model. What the user
/// attached to it is their own choice, so any text of that is.
/// </summary>
/// <param name="Files">What was read, in the order the task names it.</param>
/// <param name="Missing">Named, and not there or not readable.</param>
/// <param name="MissingFirst">Those of <paramref name="Missing"/> the task says to read first: nothing is planned without them.</param>
/// <param name="LeftOut">Named and not given, each with the reason.</param>
/// <param name="Pictures">Attached pictures, which the planner looks at itself (<see cref="PlanPictures"/>).</param>
internal sealed partial record PlanNamedFiles(IReadOnlyList<PlanNamedFiles.Given> Files, IReadOnlyList<string> Missing,
    IReadOnlyList<string> MissingFirst, IReadOnlyList<string> LeftOut, IReadOnlyList<BacklogFile>? Pictures = null)
{
    /// <param name="Cut">There is more of it than is given.</param>
    /// <param name="Attached">The user attached it to the task, by this name; otherwise the task names its path.</param>
    internal sealed record Given(string Path, string Text, bool Cut, bool Attached = false);

    internal const int MaxFiles = 12, MaxChars = 48_000, MaxTotalChars = 120_000;
    private const int MaxTold = 5, MaxPathChars = 1024;
    /// <summary>Read past the limit, so that a secret that stands across it is still found whole.</summary>
    private const int Slack = 4096;

    private static readonly HashSet<string> Documents = new(StringComparer.OrdinalIgnoreCase)
        { ".md", ".markdown", ".txt", ".rst", ".adoc", ".html", ".diff", ".patch" };

    // From the start of a word, so neither a URL nor a relative path; two slashes of either kind would be another computer on Windows.
    [GeneratedRegex(@"(?<![^\s""'`(\[<{,;:=*_|])(?:~[/\\]|/(?![/\\])|[A-Za-z]:[\\/])[^\s""'`<>()\[\]{},;|]+")]
    private static partial Regex NamedPath();

    [GeneratedRegex(@"\bread(?:\s+\w+){0,2}\s+first\b", RegexOptions.IgnoreCase)]
    private static partial Regex ReadFirst();

    // What is to be read ends with the sentence, or where the line goes on to what is to be done.
    [GeneratedRegex(@"[.;!?](?=\s|$)|(?<=\s)(?:then|write|save|put)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ReadingEnds();

    /// <summary>The place in a file: <c>:12</c>, <c>:12:3</c>, <c>:10-20</c> or <c>#heading</c>.</summary>
    [GeneratedRegex(@"(?:(?::\d+(?:-\d+)?){1,2}|(?<=\.\w+)#.*)$")]
    private static partial Regex PlaceInFile();

    /// <param name="project">The project's own folder: the planner reads its copy of that.</param>
    /// <param name="attached">What the user attached to the task: given first, and nothing is planned without it.</param>
    public static PlanNamedFiles Read(string prompt, string home, string? project, IReadOnlyList<BacklogFile>? attached = null)
    {
        var (files, missing, missingFirst, leftOut) = (new List<Given>(), new List<string>(), new List<string>(), new List<string>());
        var left = MaxTotalChars;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pictures = new List<BacklogFile>();
        foreach (var file in attached ?? [])
        {
            seen.Add(file.Path);
            try
            {
                if (PlanPictures.IsPicture(file.Name))
                {
                    if (!File.Exists(file.Path)) throw new FileNotFoundException();
                    if (PlanPictures.Refusal(file, pictures.Count) is { } why) leftOut.Add($"{file.Name} ({why})");
                    else pictures.Add(file);
                }
                else if (files.Count >= MaxFiles) leftOut.Add($"{file.Name} (at most {MaxFiles} files are given)");
                else if (left <= 0) leftOut.Add($"{file.Name} (at most {MaxTotalChars} characters are given in all)");
                else if (TextOf(file.Path, Math.Min(MaxChars, left)) is not (var text, var cut)) leftOut.Add($"{file.Name} (it is neither text nor a picture)");
                else
                {
                    files.Add(new Given(file.Name, text, cut, Attached: true));
                    left -= text.Length;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                missing.Add(file.Name);
                missingFirst.Add(file.Name);
            }
        }
        foreach (var (named, first) in Named(prompt))
        {
            if (FullPath(named, home) is not { } path || project is not null && IsIn(path, project) || !seen.Add(path)) continue;
            // Without an extension it is as likely a slash command, a route or a folder.
            if (Path.GetExtension(path) is not { Length: > 1 } kind) continue;
            if (!Documents.Contains(kind)) { leftOut.Add($"{named} (only documents are given)"); continue; }
            if (files.Count >= MaxFiles) { leftOut.Add($"{named} (at most {MaxFiles} files are given)"); continue; }
            if (left <= 0) { leftOut.Add($"{named} (at most {MaxTotalChars} characters are given in all)"); continue; }
            try
            {
                if (File.ResolveLinkTarget(path, returnFinalTarget: true) is { } target && !Documents.Contains(target.Extension))
                {
                    leftOut.Add($"{named} (it is a link to something that is no document)");
                    continue;
                }
                if (TextOf(path, Math.Min(MaxChars, left)) is not (var text, var cut)) { leftOut.Add($"{named} (it is not text)"); continue; }
                files.Add(new Given(named, text, cut));
                left -= text.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                missing.Add(named);
                if (first) missingFirst.Add(named);
            }
        }
        return new(files, missing, missingFirst, leftOut, pictures);
    }

    /// <summary>Why there is no plan, in the user's words.</summary>
    public static string Problem(IReadOnlyList<string> missing)
    {
        var told = missing.Take(MaxTold).Select(p => new string([.. p.Where(c => !char.IsControl(c)).Take(MaxPathChars)]));
        return (missing.Count == 1 ? "The task needs a file that can't be read on this host: " : "The task needs files that can't be read on this host: ")
            + string.Join(", ", told) + (missing.Count > MaxTold ? $" and {missing.Count - MaxTold} more" : "");
    }

    /// <summary>Adds them to the planner's question.</summary>
    public void Tell(StringBuilder question)
    {
        foreach (var f in Files)
        {
            question.Append(f.Attached ? "\nAttached to the task is " : "\nThe task names ").Append(f.Path).Append(". Its text:\n<<<\n").Append(f.Text).Append("\n>>>\n");
            if (f.Cut) question.Append("Only the first ").Append(f.Text.Length).Append(" characters of ").Append(f.Path).Append(" are given: the limit is reached.\n");
        }
        if (LeftOut.Count > 0) question.Append("\nThese belong to the task too, and they are not given: ").AppendJoin(", ", LeftOut).Append('\n');
        if (Missing.Count > 0) question.Append("\nThe task names these, and they are not there or can't be read: ").AppendJoin(", ", Missing).Append('\n');
    }

    private static IEnumerable<(string Path, bool First)> Named(string prompt)
    {
        foreach (var line in prompt.Split('\n'))
        {
            var first = ReadFirst().Match(line);
            var ends = !first.Success ? 0 : ReadingEnds().Match(line, first.Index + first.Length) is { Success: true } end ? end.Index : line.Length;
            foreach (Match m in NamedPath().Matches(line))
                yield return (PlaceInFile().Replace(m.Value.TrimEnd('.', ':', '!', '?', '*', '_'), ""), first.Success && m.Index > first.Index && m.Index < ends);
        }
    }

    private static string? FullPath(string named, string home)
    {
        // "..." stands for a part somebody left out, so it is no path.
        if (named.Length > MaxPathChars || named.Any(char.IsControl) || named.Split('/', '\\').Contains("...")) return null;
        // On Windows only a drive's: other forms of a whole path reach devices and other computers.
        if (OperatingSystem.IsWindows() && named[0] != '~' && named[1] != ':') return null;
        var path = named[0] == '~' ? Path.Combine(home, named[2..].TrimStart('/', '\\')) : named;
        return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : null;
    }

    private static bool IsIn(string path, string folder) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    /// <summary>Its first <paramref name="most"/> characters, without the secrets this daemon holds; null when it is not UTF-8 text.</summary>
    private static (string Text, bool Cut)? TextOf(string path, int most)
    {
        if (Directory.Exists(path)) throw new NotARegularFileException();
        using var stream = new FileStream(RegularFileOpen.Open(path, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.None), FileAccess.Read, 1);
        // A character is at most three bytes of UTF-8 for each char it takes.
        var bytes = new byte[Math.Min(stream.Length, (most + Slack) * 3L)];
        var read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        var whole = read >= stream.Length;
        string text;
        try
        {
            var decoder = new UTF8Encoding(false, throwOnInvalidBytes: true).GetDecoder();
            var chars = new char[read + 1];
            // Not flushed where the file goes on: the last character may be half read.
            text = new string(chars, 0, decoder.GetChars(bytes, 0, read, chars, 0, flush: whole));
        }
        catch (DecoderFallbackException) { return null; }
        if (text.Contains('\0')) return null;
        text = SecretText.Redact(text.TrimStart('\uFEFF'));
        if (text.Length <= most) return (text, !whole);
        return (text[..(char.IsHighSurrogate(text[most - 1]) ? most - 1 : most)], true);
    }
}
