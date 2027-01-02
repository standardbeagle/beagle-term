using BeagleTerm.PowerShell.Git;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Services;

/// <summary>
/// How often the history services start git. A start is dear on Windows, where the virus scanner looks at the program each time, so one
/// more than here needs a reason. Two looks at the same thing are right only where somebody could have changed it in between.
/// </summary>
public sealed class GitHistoryGitStartsTests
{
    private static readonly GitHistoryPreviewService Previews = new();

    private static HistoryPlan Plan(ScratchRepo repo, string steps) =>
        new([.. steps.Split(' ').Select(s => (IReadOnlyList<string>)[.. s.Split('+').Select(repo.HashOf)])], []);

    private static HistoryDraft Draft(HistoryPlan plan) => new(7, 1, [new HistoryVersion("Edit", plan)]);

    /// <summary>The git commands that <paramref name="work"/> starts, each without its options.</summary>
    private static async Task<string[]> Starts(Func<Task> work)
    {
        // A process asks for the version of its git once.
        using var hang = TestTimeouts.HangToken();
        await Previews.GitVersion(AppContext.BaseDirectory, hang.Token);
        var started = new List<string>();
        GitServiceBase.Started.Value = args => { lock (started) started.Add(Command(args)); };
        try { await work(); }
        finally { GitServiceBase.Started.Value = null; }
        return [.. started];
    }

    private static string Command(IReadOnlyList<string> args)
    {
        var at = 0;
        while (args[at].StartsWith('-')) at += args[at] == "-c" ? 2 : 1;
        return args[at];
    }

    [SkippableFact]
    public async Task APreviewOfABranchAsItIs_StartsGitFourTimes()
    {
        using var repo = new ScratchRepo("history-starts", [.. "abc".Select(c => PreparedCommit.On("feature", c.ToString())), PreparedCommit.On("main", "m")]);

        var starts = await Starts(async () => Assert.Null((await Previews.PreviewAsync(repo.Path, "main~1")).Refusal));

        Assert.Equal(["status", "rev-parse", "log", "for-each-ref"], starts);
    }

    /// <summary>However many commits there are, one process does all merges.</summary>
    [SkippableTheory]
    [InlineData("b a")]
    [InlineData("f e d c b a")]
    public async Task APreviewOfAnotherOrder_StartsAsOften_ForAnyNumberOfCommits(string steps)
    {
        Skip.If(InstalledGit.Version < GitMergeStream.MinimumGit, "a git that merges one at a time");
        using var repo = new ScratchRepo("history-starts", steps.Split(' ').Order().Select(c => PreparedCommit.On("feature", c)));
        var draft = Draft(Plan(repo, steps));

        var starts = await Starts(async () => Assert.Null((await Previews.PreviewAsync(repo.Path, "main", draftOf: _ => draft)).Refusal));

        Assert.Equal(["status", "rev-parse", "log", "for-each-ref", "merge-tree"], starts);
    }

    /// <param name="ignoresCase">As on Windows and macOS: there another branch can have the same name but for case, and is looked for.</param>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_LooksOnce_WritesACommitForEachStep_AndMovesTheBranch(bool ignoresCase)
    {
        Skip.If(InstalledGit.Version < GitMergeStream.MinimumGit, "a git that merges one at a time");
        using var repo = new ScratchRepo("history-starts", "a", "b", "c");
        repo.Git("config", "core.ignorecase", ignoresCase ? "true" : "false");
        var draft = Draft(Plan(repo, "c b a"));
        var seen = new HistorySeen(repo.HashOf("c"), repo.HashOf("Base"), draft.Version);

        var starts = await Starts(async () => Assert.Null((await new GitHistoryApplyService(Previews).ApplyAsync(repo.Path, "main", seen, _ => draft)).Refusal));

        Assert.Equal(["status", "rev-parse", "log", "for-each-ref", "merge-tree", "config", "commit-tree", "commit-tree", "commit-tree",
            "log", "pack-objects", .. ignoresCase ? ["for-each-ref"] : Array.Empty<string>(), "update-ref", "rev-list", "update-ref", "update-ref"], starts);
    }

    /// <summary>Where git changes files, the branch and the files are looked at again right before and right after it: another terminal may be at work.</summary>
    /// <param name="ignoresCase">There it also lists the names of both versions and of the index, for two that are one file on disk.</param>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyThatChangesFiles_LooksAgain_BeforeAndAfterTheCheckout(bool ignoresCase)
    {
        using var repo = new ScratchRepo("history-starts", "a", "b");
        repo.Git("config", "core.ignorecase", ignoresCase ? "true" : "false");
        var draft = Draft(new HistoryPlan([[repo.HashOf("a")]], [repo.HashOf("b")]));
        var seen = new HistorySeen(repo.HashOf("b"), repo.HashOf("Base"), draft.Version);

        var starts = await Starts(async () => Assert.Null((await new GitHistoryApplyService(Previews).ApplyAsync(repo.Path, "main", seen, _ => draft)).Refusal));

        var at = Array.IndexOf(starts, "checkout");
        Assert.Equal(("status", "status"), (starts[at - 1], starts[at + 1]));
        Assert.Equal(3, starts.Count(s => s == "status"));
        // A Mac takes two spellings of é for one, whatever the setting says.
        string[] names = ignoresCase || OperatingSystem.IsMacOS() ? ["ls-tree", "ls-tree", "ls-files"] : [];
        Assert.Equal(names, starts.Where(s => s.StartsWith("ls-", StringComparison.Ordinal)));
        Assert.InRange(starts.Length, 1, 17 + names.Length + (ignoresCase ? 1 : 0));
    }

    [SkippableFact]
    public async Task LookingForAnUnfinishedApply_ReadsTheRefs_AndNoCommitThatThePreviewHasRead()
    {
        using var repo = new ScratchRepo("history-starts", "a");
        var shown = await Previews.PreviewAsync(repo.Path, "main");

        var starts = await Starts(async () => Assert.Null(await new GitHistoryApplyService(Previews).UnfinishedAsync(repo.Path, theirs: shown.TheirHead)));

        Assert.Equal(["for-each-ref"], starts);
    }
}
