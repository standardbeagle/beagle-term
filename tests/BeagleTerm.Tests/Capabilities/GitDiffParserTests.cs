using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.PowerShell.Git;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// <see cref="GitStatusService.ParseDiffOutput"/> was rewritten from a multiline
/// <c>Regex.Split</c> + per-section <c>Split('\n')</c> + culture-sensitive <c>StartsWith</c>
/// into one ordinal line scan, because a diff at the 8 MB capture cap took seconds to parse.
/// The rewrite must not change a single field of the result, so it is checked DIFFERENTIALLY
/// against the previous implementation (<see cref="LegacyDiffParser"/>, kept verbatim) over
/// hand-written cases and a few thousand generated ones — including what the old parser did
/// with a section's trailing newline (an empty context line closing each file's last hunk),
/// which callers may already depend on.
///
/// Lives outside <c>.PowerShell.Git.</c> on purpose: that namespace is excluded from the fast
/// gate, and a parser test belongs in it.
/// </summary>
public sealed class GitDiffParserTests
{
    private static string Dump(GitDiffResult r) => JsonSerializer.Serialize(r);

    public static TheoryData<string> Cases => new()
    {
        "",
        "not a diff\n",
        "diff --git a/f b/f\n@@ -1 +1 @@\n-old\n+new\n",
        "diff --git a/f b/f\n@@ -1 +1 @@\n-old\n+new",
        "diff --git a/f b/f\r\nindex 1..2 100644\r\n--- a/f\r\n+++ b/f\r\n@@ -1,2 +1,2 @@\r\n ctx\r\n-old\r\n+new\r\n",
        "preamble\ndiff --git a/a.txt b/a.txt\nindex 1..2\n--- a/a.txt\n+++ b/a.txt\n@@ -1,3 +1,4 @@ func\n ctx\n-del\n+add1\n+add2\n\n\\ No newline at end of file\n@@ -10 +11,2 @@\n+x\n other\n",
        "diff --git a/old name b/new name\nsimilarity index 90%\nrename from old name\nrename to new name\n@@ -1 +1 @@\n-a\n+b\n",
        "diff --git a/bin.png b/bin.png\nindex 1..2\nBinary files a/bin.png and b/bin.png differ\n",
        "diff --git a/f b/f\n@@ bogus @@\n+ignored\n@@ -5,0 +6 @@\n+kept\n",
        "diff --git a/f b/f\n@@ -1 +1 @@\n-a\n+b\ndiff --git a/g b/g\n@@ -2 +2 @@\n-c\n+d\ndiff --git a/h b/h\n",
        "diff --git quoted\n@@ -1 +1 @@\n+x\n",
        "diff --git a/f b/f\n@@ -99999999999 +1 @@\n+x\n",
        "x\ndiff --git a/f b/f\n",
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void ParseDiffOutput_MatchesThePreviousParser(string diff)
        => AssertSame(diff);

    [Fact]
    public void ParseDiffOutput_MatchesThePreviousParser_OnGeneratedDiffs()
    {
        string[] pieces =
        [
            "diff --git a/p b/p", "diff --git a/x y b/z w", "diff --git nothing",
            "rename from r1", "rename to r2", "Binary files a/p and b/p differ",
            "index 1..2 100644", "--- a/p", "+++ b/p", "new file mode 100644",
            "@@ -1,2 +3,4 @@ ctx", "@@ -7 +8 @@", "@@ -0,0 +1 @@", "@@ not a hunk",
            "+added", "-deleted", " context", "", "\\ No newline at end of file", "junk",
            "+", "-", " ", "@@", "diff --git a/p b/p\r", " ctx\r", "+add\r",
            "diff --git a/ b/x", "diff --git a/x b/", "diff --git a/a b/c b/", "diff --git a/x b/ b/y",
            "diff --git a/a b/b b/c", "diff --git a/x b/y diff --git a/p b/q",
            "@@ -1, +2 @@", "@@ -1,2 +3,4 @@@", "@@ -١ +1 @@", "@@ -1٢ +1 @@", "@@ -1 +2@@",
            "@@ -1 +2 @@trailing", "@@ -1,2 +3, @@", "@@  -1 +2 @@", "@@ -99999999999 +1 @@",
        ];
        var rng = new Random(20261016);
        for (var n = 0; n < 2000; n++)
        {
            var sb = new StringBuilder();
            var count = rng.Next(0, 40);
            for (var i = 0; i < count; i++)
            {
                sb.Append(pieces[rng.Next(pieces.Length)]);
                if (i < count - 1 || rng.Next(2) == 0) sb.Append('\n');
            }
            AssertSame(sb.ToString());
        }
    }

    /// <summary>
    /// The capture cap's shape: many small files, cut off mid-line by truncation. (At the full
    /// 8 MB the previous parser took 1.7-2.7 s and allocated 426 MB; this one 0.6-1.4 s and
    /// 138 MB — the result objects themselves. Measured once, not asserted: a timing bound in
    /// a parallel suite is a flake.)
    /// </summary>
    [Fact]
    public void ParseDiffOutput_MatchesThePreviousParser_OnATruncatedManyFileDiff()
    {
        var hunk = "diff --git a/f b/f\n@@ -1 +1 @@\n-old\n+new\n";
        var diff = string.Concat(Enumerable.Repeat(hunk, 2_000))[..((64 * 1024) + 17)];

        AssertSame(diff);
    }

    private static void AssertSame(string diff)
    {
        string expected, actual;
        try { expected = Dump(WithoutSectionNewlineLine(LegacyDiffParser.ParseDiffOutput(diff),
            GitStatusService.ParseDiffOutput(diff))); }
        catch (Exception ex) { expected = "throws " + ex.GetType().Name; }
        try { actual = Dump(GitStatusService.ParseDiffOutput(diff)); }
        catch (Exception ex) { actual = "throws " + ex.GetType().Name; }
        Assert.True(expected == actual,
            $"parsers disagree on:\n{diff.Replace("\r", "\\r")}\n--- previous\n{expected}\n--- current\n{actual}");
    }

    /// <summary>
    /// The one deliberate difference: the previous parser read each file section's terminating
    /// newline as an empty context line closing its last hunk. Drop exactly that line from the
    /// oracle's answer — per file, only when it is the sole difference — and nothing else.
    /// </summary>
    private static GitDiffResult WithoutSectionNewlineLine(GitDiffResult legacy, GitDiffResult current)
    {
        if (legacy.Files.Count != current.Files.Count) return legacy;
        for (var i = 0; i < legacy.Files.Count; i++)
        {
            var file = legacy.Files[i];
            if (JsonSerializer.Serialize(file) == JsonSerializer.Serialize(current.Files[i])) continue;
            if (file.Hunks.Count == 0) continue;
            var last = file.Hunks[^1];
            if (last.Lines.Count == 0
                || last.Lines[^1] is not { Type: GitDiffLineType.Context, Content: "" }) continue;
            var trimmed = file with
            {
                Hunks = [.. file.Hunks.Take(file.Hunks.Count - 1),
                    last with { Lines = [.. last.Lines.Take(last.Lines.Count - 1)] }],
            };
            if (JsonSerializer.Serialize(trimmed) == JsonSerializer.Serialize(current.Files[i]))
                legacy.Files[i] = trimmed;
        }
        return legacy;
    }

    [Fact]
    public void ParseDiffOutput_DoesNotCloseAFilesLastHunkWithAPhantomContextLine()
    {
        var result = GitStatusService.ParseDiffOutput(
            "diff --git a/f b/f\n@@ -1,3 +1,3 @@\n a\n-b\n+B\n c\n" +
            "diff --git a/g b/g\n@@ -1 +1 @@\n-x\n+y\n");

        Assert.Equal([" a", "-b", "+B", " c"], Lines(result.Files[0]));
        Assert.Equal(["-x", "+y"], Lines(result.Files[1]));

        static string[] Lines(GitFileDiff f) => [.. f.Hunks.SelectMany(h => h.Lines).Select(l =>
            (l.Type switch { GitDiffLineType.Addition => "+", GitDiffLineType.Deletion => "-", _ => " " }) + l.Content)];
    }

    [Fact]
    public void ParseDiffOutput_KeepsABareEmptyContextLine()
    {
        // diff.suppressBlankEmpty prints an empty context line with no leading space.
        var result = GitStatusService.ParseDiffOutput("diff --git a/f b/f\n@@ -1,3 +1,3 @@\n a\n\n-b\n+B\n");

        var lines = result.Files[0].Hunks[0].Lines;
        Assert.Equal(4, lines.Count);
        Assert.Equal(GitDiffLineType.Context, lines[1].Type);
        Assert.Equal("", lines[1].Content);
    }

    /// <summary>
    /// The parser as it was before the line-scan rewrite — logic verbatim, comments and a no-op
    /// "\ No newline" branch dropped. The oracle.
    /// </summary>
    private static class LegacyDiffParser
    {
        private static readonly Regex HunkHeaderRegex = new(
            @"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@",
            RegexOptions.Compiled);

        internal static GitDiffResult ParseDiffOutput(string output, bool truncated = false)
        {
            var files = new List<GitFileDiff>();
            var totalInsertions = 0;
            var totalDeletions = 0;

            var fileSections = Regex.Split(output, @"(?=^diff --git )", RegexOptions.Multiline);

            foreach (var section in fileSections)
            {
                if (!section.StartsWith("diff --git "))
                    continue;

                var fileDiff = ParseFileDiff(section);
                files.Add(fileDiff);
                totalInsertions += fileDiff.Insertions;
                totalDeletions += fileDiff.Deletions;
            }

            return new GitDiffResult
            {
                Files = files,
                Truncated = truncated,
                Stats = new GitDiffStats
                {
                    FilesChanged = files.Count,
                    Insertions = totalInsertions,
                    Deletions = totalDeletions,
                },
            };
        }

        private static GitFileDiff ParseFileDiff(string section)
        {
            var lines = section.Split('\n');
            string? path = null;
            string? oldPath = null;
            var isBinary = false;
            var hunks = new List<GitHunk>();
            var insertions = 0;
            var deletions = 0;

            var i = 0;

            while (i < lines.Length)
            {
                var line = lines[i];

                if (line.StartsWith("diff --git "))
                {
                    var match = Regex.Match(line, @"diff --git a/(.+) b/(.+)");
                    if (match.Success)
                    {
                        oldPath = match.Groups[1].Value;
                        path = match.Groups[2].Value;
                    }
                    i++;
                }
                else if (line.StartsWith("rename from "))
                {
                    oldPath = line["rename from ".Length..];
                    i++;
                }
                else if (line.StartsWith("rename to "))
                {
                    path = line["rename to ".Length..];
                    i++;
                }
                else if (line.StartsWith("Binary files"))
                {
                    isBinary = true;
                    i++;
                }
                else if (line.StartsWith("@@"))
                {
                    break;
                }
                else
                {
                    i++;
                }
            }

            if (oldPath == path)
                oldPath = null;

            while (i < lines.Length)
            {
                if (!lines[i].StartsWith("@@"))
                {
                    i++;
                    continue;
                }

                var hunkMatch = HunkHeaderRegex.Match(lines[i]);
                if (!hunkMatch.Success)
                {
                    i++;
                    continue;
                }

                var oldStart = int.Parse(hunkMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                var oldCount = hunkMatch.Groups[2].Success
                    ? int.Parse(hunkMatch.Groups[2].Value, CultureInfo.InvariantCulture) : 1;
                var newStart = int.Parse(hunkMatch.Groups[3].Value, CultureInfo.InvariantCulture);
                var newCount = hunkMatch.Groups[4].Success
                    ? int.Parse(hunkMatch.Groups[4].Value, CultureInfo.InvariantCulture) : 1;

                var hunk = new GitHunk
                {
                    Header = lines[i],
                    OldStart = oldStart,
                    OldCount = oldCount,
                    NewStart = newStart,
                    NewCount = newCount,
                };

                i++;
                var oldLine = oldStart;
                var newLine = newStart;

                while (i < lines.Length && !lines[i].StartsWith("@@") && !lines[i].StartsWith("diff --git "))
                {
                    var hunkLine = lines[i];
                    if (hunkLine.Length == 0)
                    {
                        hunk.Lines.Add(new GitDiffLine
                        {
                            Type = GitDiffLineType.Context,
                            Content = string.Empty,
                            OldLineNumber = oldLine,
                            NewLineNumber = newLine,
                        });
                        oldLine++;
                        newLine++;
                    }
                    else if (hunkLine[0] == '+')
                    {
                        hunk.Lines.Add(new GitDiffLine
                        {
                            Type = GitDiffLineType.Addition,
                            Content = hunkLine[1..],
                            NewLineNumber = newLine,
                        });
                        newLine++;
                        insertions++;
                    }
                    else if (hunkLine[0] == '-')
                    {
                        hunk.Lines.Add(new GitDiffLine
                        {
                            Type = GitDiffLineType.Deletion,
                            Content = hunkLine[1..],
                            OldLineNumber = oldLine,
                        });
                        oldLine++;
                        deletions++;
                    }
                    else if (hunkLine[0] == ' ')
                    {
                        hunk.Lines.Add(new GitDiffLine
                        {
                            Type = GitDiffLineType.Context,
                            Content = hunkLine[1..],
                            OldLineNumber = oldLine,
                            NewLineNumber = newLine,
                        });
                        oldLine++;
                        newLine++;
                    }

                    i++;
                }

                hunks.Add(hunk);
            }

            return new GitFileDiff
            {
                Path = path ?? string.Empty,
                OldPath = oldPath,
                Hunks = hunks,
                Insertions = insertions,
                Deletions = deletions,
                IsBinary = isBinary,
            };
        }
    }
}
