using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Services;

/// <summary>Some of a commit's changes, through the git of this machine: exactly those, in exactly their place.</summary>
public sealed class HistoryChangesTests
{
    private static readonly string[] Words = ["a", "b", "", "}", "x 1", "x 2", "x 3"];
    private int _files;

    /// <summary>
    /// Without the changes before it, git puts a change on the wrong line and says nothing (69 of 194 in a first try). The
    /// expected text is put together here, without git.
    /// </summary>
    [SkippableTheory]
    [InlineData("\n", false)]
    [InlineData("\r\n", false)]
    // Short files whose lines are nearly the same: one line further there is nearly always one that fits too.
    [InlineData("\n", true)]
    [InlineData("\r\n", true)]
    public void AnyChoice_IsExact(string eol, bool alike)
    {
        using var repo = new ScratchRepo("history-changes");
        if (alike) repo.Git("config", "apply.ignoreWhitespace", "change");
        string[] words = alike ? ["}", "\t}", "  }"] : Words;
        var random = new Random(15);
        var choices = 0;
        // Every round starts git many times, which takes far longer on Windows.
        var rounds = (alike ? 40 : 15) / (OperatingSystem.IsWindows() ? 5 : 1);
        for (var round = 0; round < rounds; round++)
        {
            List<string> old = [.. Enumerable.Range(0, alike ? random.Next(2, 7) : random.Next(4, 30)).Select(_ => words[random.Next(words.Length)])];
            var now = new List<string>();
            foreach (var line in old)
            {
                var what = random.NextDouble();
                if (what is >= .12 and < .24) now.Add("added " + random.Next(4));
                if (what >= .12) now.Add(what is >= .24 and < .34 ? "changed" : line);
            }
            string Text(List<string> lines) => string.Join(eol, lines) + (random.Next(2) == 0 ? "" : eol);
            var before = Text(old);
            repo.Commit("Old", ("a.txt", before));
            var commit = repo.Commit("New", ("a.txt", Text(now)));
            if (Changes(repo, commit) is not [{ Parts.Count: > 0 } file]) continue;
            Assert.Equal(repo.Git("rev-parse", commit + "^{tree}"), Applied(repo, commit, HistoryChanges.Patch(file, null)!));

            for (var i = 0; i < 3; i++)
            {
                int[] chosen = [.. Enumerable.Range(0, file.Parts.Count).Where(_ => random.Next(2) == 0)];
                if (chosen.Length == 0) continue;
                choices++;
                var tree = Applied(repo, commit, HistoryChanges.Patch(file, chosen)!);
                Assert.Equal(ByHand(before, chosen.Select(c => file.Parts[c])), Bytes(repo, tree + ":a.txt"));
            }
        }
        Assert.InRange(choices, OperatingSystem.IsWindows() ? 1 : 20, int.MaxValue);
    }

    [SkippableTheory]
    [InlineData("core.autocrlf", "true")]
    [InlineData("apply.whitespace", "fix")]
    [InlineData("apply.ignoreWhitespace", "change")]
    [InlineData("diff.noprefix", "true")]
    [InlineData("diff.algorithm", "histogram")]
    [InlineData("diff.interHunkContext", "9")]
    [InlineData("diff.context", "5")]
    public void TheUsersSettings_ChangeNothing(string name, string value)
    {
        using var repo = new ScratchRepo("history-changes");
        repo.Commit("Old", ("a.txt", "1 \r\n2\r\n3\r\n4\r\n5\r\n"));
        var commit = repo.Commit("New", ("a.txt", "one \r\n2\r\nthree\r\n4\r\nfive\r\n"));
        var without = Assert.Single(Changes(repo, commit)!);
        repo.Git("config", name, value);

        var file = Assert.Single(Changes(repo, commit)!);

        Assert.Equal(3, file.Parts.Count);
        Assert.Equal(without.Whole, file.Whole);
        Assert.Equal("1 \r\n2\r\nthree\r\n4\r\n5\r\n", Bytes(repo, Applied(repo, commit, HistoryChanges.Patch(file, [1])!) + ":a.txt"));
    }

    [SkippableFact]
    public void TextThatIsNotUtf8_StaysAsItIs()
    {
        using var repo = new ScratchRepo("history-changes");
        void Put(string latin) => File.WriteAllBytes(Path.Combine(repo.Path, "a.txt"), Encoding.Latin1.GetBytes(latin));
        Put("\u00e9\nb\nc\n");
        repo.Git("add", "a.txt");
        repo.Commit("Old");
        Put("\u00e8\nb\n\u00ff\n");
        repo.Git("add", "a.txt");
        var commit = repo.Commit("New");

        var file = Assert.Single(Changes(repo, commit)!);

        Assert.Equal("\u00e9\nb\n\u00ff\n", Bytes(repo, Applied(repo, commit, HistoryChanges.Patch(file, [1])!) + ":a.txt"));
    }

    [SkippableFact]
    public void NewDeletedAndBinaryFiles_GoWhole_AndEachOneAlone()
    {
        using var repo = new ScratchRepo("history-changes");
        repo.Commit("Old", ("binary", "\0one"), ("gone.txt", "a\nb\n"), ("text.txt", "diff --git a/x b/x\n@@ -1 +1 @@\n"));
        repo.Git("rm", "-q", "gone.txt");
        var commit = repo.Commit("New", ("binary", "\0two"), ("empty", ""), ("new \u00fc.txt", "n\n"), ("text.txt", "@@ -1 +1 @@\ndiff --git a/x b/x\n"));

        var files = Changes(repo, commit)!;

        Assert.Equal(["binary", "empty", "gone.txt", "new \u00fc.txt", "text.txt"], files.Select(f => f.Path));
        Assert.Equal(["text.txt"], files.Where(f => f.Parts.Count > 0).Select(f => f.Path));
        foreach (var file in files)
            Assert.Equal(file.Path, repo.Git("-c", "core.quotePath=false", "diff-tree", "-r", "--name-only", commit + "^", Applied(repo, commit, HistoryChanges.Patch(file, null)!)));
        Assert.Equal(repo.Git("rev-parse", commit + "^{tree}"),
            Applied(repo, commit, string.Concat(files.Select(f => HistoryChanges.Patch(f, null)))));
    }

    [SkippableFact]
    public void AFileWithANewMode_GoesWhole()
    {
        using var repo = new ScratchRepo("history-changes");
        repo.Commit("Old", ("run.sh", "1\n2\n3\n"));
        repo.Write("run.sh", "one\n2\nthree\n");
        repo.Git("add", "run.sh");
        repo.Git("update-index", "--chmod=+x", "run.sh");
        repo.Git("-c", "commit.gpgsign=false", "commit", "-q", "-m", "New");

        var file = Assert.Single(Changes(repo, "HEAD")!);

        Assert.Empty(file.Parts);
        Assert.Equal(repo.Git("rev-parse", "HEAD^{tree}"), Applied(repo, "HEAD", HistoryChanges.Patch(file, null)!));
    }

    [SkippableFact]
    public void AChangeTheCommitDoesNotHave_GivesNoPatch()
    {
        using var repo = new ScratchRepo("history-changes");
        var file = Assert.Single(Changes(repo, repo.Commit("New", ("shared.txt", "changed\n")))!);

        Assert.NotNull(HistoryChanges.Patch(file, [0]));
        foreach (int[] none in new int[][] { [], [1], [-1], [0, 1] }) Assert.Null(HistoryChanges.Patch(file, none));
        Assert.Null(HistoryChanges.Read(file.Whole, []));
        Assert.Null(HistoryChanges.Read(file.Whole, ["not UTF-8 \uFFFD.txt"]));
        Assert.Null(HistoryChanges.Read("something else\n", ["shared.txt"]));
    }

    /// <summary>A partial clone gets the texts it does not have when they are needed, and all of them at once.</summary>
    [SkippableFact]
    public async Task InAPartialClone_TheTextsAreFetchedTogether()
    {
        InstalledGit.SkipUnlessItPreviews();
        using var repo = new ScratchRepo("history-changes");
        (string, string)[] Files(string text) => [.. Enumerable.Range(0, 5).Select(i => ($"{i}.txt", $"{i} {text}\n"))];
        repo.Commit("Old", Files("old"));
        var commit = repo.Commit("New", Files("new"));
        repo.Git("config", "uploadpack.allowFilter", "true");
        var clone = repo.Beside("partial");
        repo.Git("clone", "-q", "--no-checkout", "--filter=blob:none", new Uri(repo.Path).AbsoluteUri, clone);
        int Packs() => Directory.GetFiles(Path.Combine(clone, ".git", "objects", "pack"), "*.pack").Length;
        var before = Packs();

        var changes = await new GitHistoryPreviewService().ChangesAsync(clone, commit);

        Assert.Null(changes.Refusal);
        Assert.Equal("-0 old\n+0 new\n", changes.Files[0].Parts[0].Text);
        Assert.InRange(Packs() - before, 0, 1);
    }

    private IReadOnlyList<HistoryFileChange>? Changes(ScratchRepo repo, string commit)
    {
        var output = repo.Beside($"{_files++}.diff");
        repo.Git([.. HistoryChanges.DiffArguments, "--output=" + output, commit + "^", commit]);
        var names = repo.Git("diff-tree", "-r", "-z", "--name-only", "--no-renames", commit + "^", commit);
        return HistoryChanges.Read(File.ReadAllText(output, Encoding.Latin1), names.Split('\0', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>The files of the commit's parent with the patch, as a tree. The index is the test repository's own.</summary>
    private string Applied(ScratchRepo repo, string commit, string patch)
    {
        var input = repo.Beside($"{_files++}.patch");
        File.WriteAllText(input, patch, Encoding.Latin1);
        repo.Git("read-tree", commit + "^");
        repo.Git([.. HistoryChanges.ApplyArguments, input]);
        var tree = repo.Git("write-tree");
        repo.Git("read-tree", "HEAD");
        return tree;
    }

    /// <summary>The exact bytes, one character each: git unpacks the file, and no filter or line end setting has a say.</summary>
    private string Bytes(ScratchRepo repo, string blob)
    {
        var hash = repo.Git("rev-parse", blob);
        var name = repo.Git("-c", "core.autocrlf=false", "unpack-file", hash);
        var file = Path.Combine(repo.Path, name);
        try { return File.ReadAllText(file, Encoding.Latin1); }
        finally { File.Delete(file); }
    }

    private static string ByHand(string before, IEnumerable<string> parts)
    {
        List<string> lines = [.. Regex.Split(before, "(?<=\n)").Where(l => l.Length > 0)];
        var (text, at) = (new StringBuilder(), 0);
        foreach (var part in parts)
        {
            var place = Regex.Match(part, @"\A@@ -(\d+)(?:,(\d+))? ");
            var removed = place.Groups[2].Success ? int.Parse(place.Groups[2].Value) : 1;
            var start = int.Parse(place.Groups[1].Value) - (removed == 0 ? 0 : 1);
            text.AppendJoin("", lines[at..start]);
            at = start + removed;
            foreach (Match line in Regex.Matches(part, @"^\+([^\n]*\n)(\\)?", RegexOptions.Multiline))
                text.Append(line.Groups[2].Success ? line.Groups[1].Value[..^1] : line.Groups[1].Value);
        }
        return text.AppendJoin("", lines[at..]).ToString();
    }
}
