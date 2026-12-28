using BeagleTerm.PowerShell.Git;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Services;

/// <summary>Apply where a file system or git itself treats names and open files in its own way: Windows and macOS.</summary>
public sealed class GitHistoryApplyPlatformTests
{
    [SkippableFact]
    public async Task ANameThatChangesOnlyItsCase_IsNoFileLeftBehind()
    {
        using var repo = new ScratchRepo("history-apply-case");
        repo.Commit("a", ("Readme.txt", "one\n"));
        repo.Git("mv", "Readme.txt", "README.txt");
        repo.Commit("b");

        var applied = await Apply(repo, drop: "b");

        Assert.Null(applied.Refusal);
        Assert.Empty(applied.NotWritten);
        Assert.Contains("Readme.txt", Names(repo));
        Assert.DoesNotContain("README.txt", Names(repo));
        Assert.Equal("", repo.Git("status", "--porcelain"));
    }

    [SkippableFact]
    public async Task ANewNameThatDiffersOnlyInCase_IsWritten()
    {
        using var repo = new ScratchRepo("history-apply-case");
        repo.Commit("a", ("Readme.txt", "one\n"));
        repo.Git("mv", "Readme.txt", "README.txt");
        repo.Commit("b", ("README.txt", "two\n"));
        var service = new GitHistoryApplyService(new GitHistoryPreviewService());
        var applied = await Apply(repo, drop: "b");

        var back = await service.GoBackAsync(repo.Path, applied.RestorePoint!, applied.After!);

        Assert.Null(back.Refusal);
        Assert.Empty(back.NotWritten);
        Assert.Equal("two\n", File.ReadAllText(Path.Combine(repo.Path, "README.txt")));
        Assert.Contains("README.txt", Names(repo));
        Assert.Equal("", repo.Git("status", "--porcelain"));
    }

    [SkippableFact]
    public async Task ThroughLineEndConversion_FilesAreCleanAfterwards()
    {
        using var repo = new ScratchRepo("history-apply-crlf");
        repo.Commit("a", ("one.txt", "1\n"), ("mine.txt", "1\n"));
        repo.Commit("b", ("one.txt", "1\n2\n"));
        repo.Git("config", "core.autocrlf", "true");
        File.Delete(Path.Combine(repo.Path, "one.txt"));
        repo.Git("checkout", "-q", "--", "one.txt");
        Assert.Equal("1\r\n2\r\n", File.ReadAllText(Path.Combine(repo.Path, "one.txt")));
        repo.Write("mine.txt", "my own work\r\n");

        var applied = await Apply(repo, drop: "b");

        Assert.Null(applied.Refusal);
        Assert.Empty(applied.NotWritten);
        Assert.Equal("1\r\n", File.ReadAllText(Path.Combine(repo.Path, "one.txt")));
        Assert.Equal("my own work\r\n", File.ReadAllText(Path.Combine(repo.Path, "mine.txt")));
        Assert.Equal("M mine.txt", repo.Git("status", "--porcelain"));
    }

    [SkippableTheory]
    [InlineData("caf\u00e9 \u65e5\u672c.txt")]
    [InlineData("cafe\u0301.txt")]
    public async Task NamesWithAccents_AreWritten(string name)
    {
        using var repo = new ScratchRepo("history-apply-names");
        repo.Commit("a", (name, "one\n"));
        repo.Commit("b", (name, "two\n"));

        var applied = await Apply(repo, drop: "b");

        Assert.Null(applied.Refusal);
        Assert.Empty(applied.NotWritten);
        Assert.Equal("one\n", File.ReadAllText(Path.Combine(repo.Path, name)));
        Assert.Equal("", repo.Git("status", "--porcelain"));
    }

    [SkippableFact]
    public async Task AFileAnotherProgramHoldsOpen_IsNamed_AndNothingWaitsForAnAnswer()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "elsewhere an open file can be replaced");
        using var repo = new ScratchRepo("history-apply-open");
        repo.Commit("a", ("held.txt", "one\n"), ("free.txt", "one\n"));
        repo.Commit("b", ("held.txt", "two\n"), ("free.txt", "two\n"));

        HistoryApplied applied;
        using (new FileStream(Path.Combine(repo.Path, "held.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            applied = await Apply(repo, drop: "b");

        Assert.Null(applied.Refusal);
        Assert.Equal(["held.txt"], applied.NotWritten);
        Assert.Contains("held.txt", applied.Message);
        Assert.Equal("two\n", File.ReadAllText(Path.Combine(repo.Path, "held.txt")));
        Assert.Equal("one\n", File.ReadAllText(Path.Combine(repo.Path, "free.txt")));
    }

    /// <summary>Another file changes too, and it comes first: git must not have written that one when it finds out.</summary>
    [SkippableTheory]
    [InlineData("w/aux.txt", HistoryApplyRefusal.GitRefused)]
    [InlineData("long folder", HistoryApplyRefusal.PathTooLong)]
    [InlineData("long name", HistoryApplyRefusal.PathTooLong)]
    public async Task ANameWindowsCannotHave_StopsApplyBeforeAnythingChanges(string name, string refusal)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "only there");
        using var repo = new ScratchRepo("history-apply-reserved");
        if (name == "long folder") name = string.Join('/', Enumerable.Repeat(new string('d', 60), 5)) + "/f.txt";
        // The folder itself still fits.
        if (name == "long name") name = "d/" + new string('n', 258 - repo.Path.Length);
        repo.Commit("a", ("a.txt", "one\n"));
        var head = repo.Commit("b", ("a.txt", "two\n"));
        OnMain(repo, name);

        var applied = await Apply(repo, drop: "b");

        Assert.Equal(refusal, applied.Refusal);
        Assert.Contains(name, applied.Message);
        Assert.Equal(head, repo.Git("rev-parse", "feature"));
        Assert.Equal("", repo.Git("status", "--porcelain"));
        Assert.Equal("", repo.Git("for-each-ref", "refs/beagle/"));

        if (refusal != HistoryApplyRefusal.PathTooLong) return;
        repo.Git("config", "core.longpaths", "true");
        applied = await Apply(repo, drop: "b");
        Assert.Null(applied.Refusal);
        Assert.Empty(applied.NotWritten);
        Assert.True(File.Exists(Path.Combine(repo.Path, name)));
    }

    /// <summary>With the setting that git makes on such a disk, so this runs everywhere.</summary>
    [SkippableTheory]
    [InlineData("Shared.txt")]
    [InlineData("SHARED.txt/f.txt")]
    public async Task ANameThatDiffersFromAnotherOnlyInCase_StopsApplyBeforeAnythingChanges(string name)
    {
        using var repo = new ScratchRepo("history-apply-clash");
        repo.Git("config", "core.ignorecase", "true");
        var head = repo.Commit("a", ("a.txt", "a\n"));
        OnMain(repo, name);

        var applied = await Apply(repo);

        Assert.Equal((HistoryApplyRefusal.CaseClash, name), (applied.Refusal, applied.Message));
        Assert.Equal(head, repo.Git("rev-parse", "feature"));
        Assert.Equal("shared\n", File.ReadAllText(Path.Combine(repo.Path, "shared.txt")));
        Assert.Equal("", repo.Git("status", "--porcelain"));
        Assert.Equal("", repo.Git("for-each-ref", "refs/beagle/"));
    }

    [SkippableFact]
    public async Task OneAccentWrittenInTwoWays_IsOneFileOnAMac()
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "elsewhere they are two files");
        using var repo = new ScratchRepo("history-apply-accent");
        repo.Git("config", "core.ignorecase", "false");
        repo.Git("config", "core.precomposeunicode", "false");
        var head = repo.Commit("a", ("caf\u00e9.txt", "mine\n"));
        OnMain(repo, "cafe\u0301.txt");

        var applied = await Apply(repo);

        Assert.Equal(HistoryApplyRefusal.CaseClash, applied.Refusal);
        Assert.Equal(head, repo.Git("rev-parse", "feature"));
        Assert.Equal("mine\n", File.ReadAllText(Path.Combine(repo.Path, "caf\u00e9.txt")));
    }

    /// <summary>It is in no commit, and git writes over it without a word where the two names are one file.</summary>
    [SkippableTheory]
    [InlineData("notes.txt", "NOTES.txt")]
    [InlineData("docs/a.txt", "DOCS")]
    [InlineData("docs", "DOCS/a.txt")]
    public async Task ANewFileThatIsStagedOnly_IsNotWrittenOver(string mine, string theirs)
    {
        using var repo = new ScratchRepo("history-apply-staged-case");
        repo.Git("config", "core.ignorecase", "true");
        var head = repo.Commit("a", ("a.txt", "a\n"));
        OnMain(repo, theirs);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(repo.Path, mine))!);
        repo.Write(mine, "mine\n");
        repo.Git("add", mine);

        var applied = await Apply(repo);

        Assert.Equal((HistoryApplyRefusal.CaseClash, theirs), (applied.Refusal, applied.Message));
        Assert.Equal(head, repo.Git("rev-parse", "feature"));
        Assert.Equal("mine\n", File.ReadAllText(Path.Combine(repo.Path, mine)));
        Assert.Equal("A  " + mine, repo.Git("status", "--porcelain"));
    }

    [SkippableFact]
    public async Task ABranchCheckedOutWithOtherCase_IsNotMoved()
    {
        using var repo = new ScratchRepo("history-apply-branch-case");
        repo.Git("config", "core.ignorecase", "true");
        repo.Commit("a", ("a.txt", "a\n"));
        var head = repo.Commit("b", ("b.txt", "b\n"));
        if (OperatingSystem.IsLinux()) repo.Git("branch", "Feature");
        repo.Git("checkout", "-q", "Feature");

        var applied = await Apply(repo, drop: "b");

        Assert.Equal((HistoryApplyRefusal.BranchCase, "feature"), (applied.Refusal, applied.Message));
        Assert.Equal(head, repo.Git("rev-parse", "feature"));
    }

    /// <summary>On a disk that tells the two names apart, the old file is one that was left behind.</summary>
    [SkippableFact]
    public async Task WhereTheDiskTellsCaseApart_AFileThatStayed_IsStillNamed()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "elsewhere the two are one file");
        Skip.If(Environment.UserName == "root", "needs a folder this user may not write in");
        using var repo = new ScratchRepo("history-apply-case");
        Directory.CreateDirectory(Path.Combine(repo.Path, "d"));
        repo.Commit("a", ("d/Readme.txt", "one\n"));
        repo.Git("mv", "d/Readme.txt", "d/README.txt");
        repo.Commit("b");
        var folder = Path.Combine(repo.Path, "d");
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.Contains("d/README.txt", (await Apply(repo, drop: "b")).NotWritten);
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>One more commit on main with a file that is never written to this disk.</summary>
    private static void OnMain(ScratchRepo repo, string name)
    {
        repo.Git("checkout", "-q", "main");
        repo.Git("-c", "core.protectNTFS=false", "-c", "core.ignorecase=false", "update-index", "--add", "--cacheinfo", $"100644,{repo.Git("rev-parse", "main:shared.txt")},{name}");
        var tree = repo.Git("-c", "core.protectNTFS=false", "write-tree");
        repo.Git("reset", "-q");
        repo.Git("checkout", "-q", "feature");
        repo.Git("update-ref", "refs/heads/main", repo.Git("commit-tree", "-p", "main", "-m", "On main", tree));
    }

    private static string?[] Names(ScratchRepo repo) => [.. Directory.EnumerateFiles(repo.Path).Select(Path.GetFileName)];

    /// <summary>The branch on main, without the commit of this subject.</summary>
    private static async Task<HistoryApplied> Apply(ScratchRepo repo, string? drop = null)
    {
        using var hang = TestTimeouts.HangToken();
        var commits = repo.Git("log", "--reverse", "--format=%s %H", "main..feature").Split('\n').Select(l => l.Split(' ')).ToList();
        var plan = new HistoryPlan(
            [.. commits.Where(c => c[0] != drop).Select(c => (IReadOnlyList<string>)[c[1]])], [.. commits.Where(c => c[0] == drop).Select(c => c[1])]);
        var draft = new HistoryDraft(7, 1, [new HistoryVersion("Edit", plan)]);
        var preview = new GitHistoryPreviewService();
        var shown = await preview.PreviewAsync(repo.Path, "main", hang.Token, _ => draft);
        return await new GitHistoryApplyService(preview)
            .ApplyAsync(repo.Path, "main", new HistorySeen(shown.Head!, shown.OntoHash!, draft.Version), _ => draft, hang.Token);
    }
}
