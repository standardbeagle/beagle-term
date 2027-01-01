using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.HostDuties;
using BeagleTerm.SessionServer.Lifetimes;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Branches;

/// <summary>
/// What keeps a merged branch and its worktree, the settings, and the wire, over the host's git. How a removal goes, is cut off and is
/// undone in the life of an item is the statewalk model <c>merged-cleanup</c>.
/// </summary>
public sealed class MergedCleanupTests : IDisposable
{
    private const string Project = "app";
    private readonly TestTempDir _temp = TestTempDir.Create("merged");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly List<string> _flagged = [];
    private readonly Dictionary<string, bool> _terminals = [];
    private readonly LifetimeStore _records;
    private readonly BranchDrops _drops;
    private readonly BranchLedger _ledger;
    private GitHubWork? _requests;
    private Func<BranchFacts, string?, BranchClaim?> _claim = (f, _) => f.Name.StartsWith("bl/", StringComparison.Ordinal) ? BranchClaim.Ended : null;

    public MergedCleanupTests()
    {
        _records = new LifetimeStore(Under("records"), _time);
        _drops = new BranchDrops(Under("drops"), _time);
        _ledger = new BranchLedger(new BacklogMain(_time), _drops, _time)
        {
            FoldersOf = _ => [Checkout], WorkersOf = (_, _) => BranchWorkers.None, RequestsOf = (_, _) => Task.FromResult(_requests),
            Merged = new MergedCleanup(time: _time) { Unproven = (path, _) => _flagged.Add(path) },
            Lifetimes = new LifetimeKeeper(_records, _time) { Temporary = Under("temporary"), TerminalRuns = r => _terminals.TryGetValue(r.Thing.Name, out var runs) ? runs : null },
        };
    }

    public void Dispose()
    {
        _ledger.Merged.Dispose();
        // git writes loose objects read-only; Windows refuses those on delete.
        if (OperatingSystem.IsWindows())
            foreach (var file in Directory.EnumerateFiles(_temp.Path, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        _temp.Dispose();
    }

    private string Under(string name) => Path.Combine(_temp.Path, name);
    private string Checkout => Under("app");
    private string Remote => Under("remote.git");
    private string Repository => Path.Combine(Checkout, ".git");
    private string Tree(string branch) => Under("wt-" + branch.Replace('/', '-'));

    private static async Task<string> Git(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunCappedAsync("git",
            ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false", .. args], CancellationToken.None,
            new ProcessRunner.Options { Timeout = TimeSpan.FromSeconds(60), NullStandardInput = true });
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout.Trim();
    }

    /// <summary>A branch in a worktree of its own, with a commit that is pushed and was merged into main.</summary>
    private async Task<string> Merged(string branch = "bl/one")
    {
        if (!Directory.Exists(Checkout))
        {
            await Git(_temp.Path, "init", "-q", "--bare", "-b", "main", Remote);
            await Git(_temp.Path, "clone", "-q", Remote, Checkout);
            // For the git of the product too, which writes the files of a branch that is brought back.
            await Git(Checkout, "config", "core.autocrlf", "false");
            await Git(Checkout, "checkout", "-q", "-B", "main");
            await File.WriteAllTextAsync(Path.Combine(Checkout, ".gitignore"), ".env\nout/\n");
            await File.WriteAllTextAsync(Path.Combine(Checkout, "sample.env"), "PORT=1\n");
            await Git(Checkout, "add", "-A");
            await Git(Checkout, "commit", "-q", "-m", "first");
            await Git(Checkout, "push", "-q", "-u", "origin", "main");
        }
        var tree = Tree(branch);
        await Git(Checkout, "worktree", "add", "-q", "-b", branch, tree);
        var file = branch.Replace('/', '-') + ".txt";
        await File.WriteAllTextAsync(Path.Combine(tree, file), "work\n");
        await Git(tree, "add", file);
        await Git(tree, "commit", "-q", "-m", branch);
        await Git(tree, "push", "-q", "origin", branch);
        await Git(Checkout, "merge", "-q", "--no-ff", branch, "-m", "merge " + branch);
        await Git(Checkout, "push", "-q", "origin", "main");
        return tree;
    }

    private Task<int> Tidy()
    {
        _ledger.Merged.BeginRun();
        return _ledger.TidyAsync(Project, _claim, CancellationToken.None);
    }

    private async Task<bool> IsHere(string branch) => (await Git(Checkout, "branch", "--list", branch)).Length > 0;
    private async Task<bool> IsThere(string branch) => (await Git(Remote, "branch", "--list", branch)).Length > 0;
    private MergedFinding Finding(string branch = "bl/one") => _ledger.Merged.Found.Single(f => f.Branch == branch);

    /// <summary>A run takes nothing of the branch, for this reason.</summary>
    private async Task Stays(MergedVerdict verdict, string why, string branch = "bl/one")
    {
        Assert.Equal(0, await Tidy());
        Assert.Equal(verdict, Finding(branch).Verdict);
        Assert.Contains(why, Finding(branch).Why);
        Assert.True(Directory.Exists(Tree(branch)) && await IsHere(branch) && await IsThere(branch));
        Assert.Empty(_drops.Merged());
    }

    private async Task Goes(string branch = "bl/one")
    {
        Assert.Equal(1, await Tidy());
        Assert.False(Directory.Exists(Tree(branch)) || await IsHere(branch) || await IsThere(branch));
        Assert.DoesNotContain(Directory.EnumerateDirectories(_temp.Path), d => d.EndsWith(WorktreeRemoval.Aside, StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_a_build_left_goes_with_the_folder_and_a_copy_of_a_committed_file_is_no_secret()
    {
        var tree = await Merged();
        Directory.CreateDirectory(Path.Combine(tree, "out"));
        await File.WriteAllTextAsync(Path.Combine(tree, "out", "sample.env"), "PORT=1\n");
        await Goes();
        Assert.Equal(("bl/one", tree), (_drops.Merged().Single().Branch, _drops.Merged().Single().Worktree));
        Assert.Empty(_ledger.Merged.Found);
    }

    [Theory]
    [InlineData(".env")]
    [InlineData("out/data/local.sqlite")]
    [InlineData("out/server.PEM")]
    public async Task An_ignored_file_that_may_hold_keys_or_data_keeps_all_and_is_flagged_once(string file)
    {
        var tree = await Merged();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(tree, file))!);
        await File.WriteAllTextAsync(Path.Combine(tree, file), "x");
        await Stays(MergedVerdict.Unproven, file);
        await Stays(MergedVerdict.Unproven, file);
        Assert.Equal([tree], _flagged);

        await _ledger.Merged.SetKeepFilesAsync(["*.other"]);
        await Goes();
    }

    [Theory]
    [InlineData("stash", false, "git stash")]
    [InlineData("lock", false, "locked")]
    [InlineData("half", false, "half done")]
    [InlineData("nested", true, "another repository")]
    [InlineData("loose", true, "on no branch")]
    [InlineData("assumed", true, "overlook changes of bl-one.txt")]
    [InlineData("skipped", true, "overlook changes of bl-one.txt")]
    [InlineData("request", false, "pull request 7")]
    [InlineData("needed", false, "the terminal t1")]
    public async Task What_somebody_may_still_want_keeps_all(string what, bool unproven, string why)
    {
        var tree = await Merged();
        switch (what)
        {
            case "stash":
                await File.AppendAllTextAsync(Path.Combine(tree, "bl-one.txt"), "more\n");
                await Git(tree, "stash", "push", "-q");
                break;
            case "lock": await Git(Checkout, "worktree", "lock", tree); break;
            case "half": Directory.CreateDirectory(Path.Combine(await Git(tree, "rev-parse", "--absolute-git-dir"), "rebase-merge")); break;
            case "nested": await Git(_temp.Path, "init", "-q", Path.Combine(tree, "out", "other")); break;
            case "loose":
                await Git(tree, "checkout", "-q", "--detach");
                await File.WriteAllTextAsync(Path.Combine(tree, "loose.txt"), "x");
                await Git(tree, "add", "loose.txt");
                await Git(tree, "commit", "-q", "-m", "loose");
                await Git(tree, "checkout", "-q", "bl/one");
                break;
            case "assumed" or "skipped":
                await Git(tree, "update-index", what == "assumed" ? "--assume-unchanged" : "--skip-worktree", "bl-one.txt");
                await File.AppendAllTextAsync(Path.Combine(tree, "bl-one.txt"), "more\n");
                break;
            case "request":
                _requests = new GitHubWork(GitHubWorkStates.Ok, PullRequestsTotal: 1, DefaultBranch: "main")
                {
                    PullRequests = [new GitHubPullRequest(7, "next", "https://example.com/pr", null, false, 0, 0, "other", "", false, "yes", null, [], new GitHubChecks("passed", 1, 0, 0, 0, 0, [], []), null, []) { Base = "bl/one" }],
                };
                break;
            case "needed":
                _terminals["t1"] = true;
                _records.Write(Thing.Terminal("t1"), LifetimeOwner.User, LifetimeEnd.WithOwner, needs: [Thing.Worktree(tree)]);
                break;
        }
        await Stays(unproven ? MergedVerdict.Unproven : MergedVerdict.Stays, why);
    }

    [Fact]
    public async Task A_branch_nobody_put_down_the_owner_of_stays_and_one_that_was_made_to_stay_is_no_business_of_the_clean_up()
    {
        await Merged("mine");
        await Stays(MergedVerdict.Unproven, "nobody put down", "mine");
        Assert.Equal([Tree("mine")], _flagged);

        _records.Write(Thing.Worktree(Tree("mine")), LifetimeOwner.User, LifetimeEnd.AsAskedBy(agent: false));
        Assert.Equal(0, await Tidy());
        Assert.Empty(_ledger.Merged.Found);
        Assert.True(Directory.Exists(Tree("mine")));
    }

    [Fact]
    public async Task What_an_agent_asked_for_goes_once_it_is_merged_and_never_before_anything_was_done_on_it()
    {
        await Merged("topic");
        await Git(Checkout, "worktree", "add", "-q", "-b", "fresh", Tree("fresh"));
        _terminals["t1"] = true;
        foreach (var branch in new[] { "topic", "fresh" }) _records.Write(Thing.Worktree(Tree(branch)), LifetimeOwner.Terminal("t1"), LifetimeEnd.AsAskedBy(agent: true));
        Assert.Equal(1, await Tidy());
        Assert.False(Directory.Exists(Tree("topic")) || await IsHere("topic") || await IsThere("topic"));
        Assert.True(Directory.Exists(Tree("fresh")));
        Assert.Contains("nothing was committed", Finding("fresh").Why);

        _terminals["t1"] = false;
        Assert.Equal(1, await Tidy());
        Assert.False(Directory.Exists(Tree("fresh")));
    }

    [Fact]
    public async Task A_record_is_of_the_branch_it_was_written_for_and_not_of_a_later_one_of_that_name()
    {
        await Merged("fix");
        var old = new LifetimeStore(Under("records"), new FakeTimeProvider(DateTimeOffset.UtcNow.AddHours(-1)));
        foreach (var thing in new[] { Thing.Branch(Repository, "fix"), Thing.Worktree(Tree("fix")) }) old.Write(thing, LifetimeOwner.Item("bl_gone"), LifetimeEnd.Merged);
        await Stays(MergedVerdict.Unproven, "earlier branch", "fix");

        _records.Write(Thing.Branch(Repository, "fix"), LifetimeOwner.Item("bl_gone"), LifetimeEnd.Merged);
        _records.Write(Thing.Worktree(Tree("fix")), LifetimeOwner.Item("bl_gone"), LifetimeEnd.Merged);
        await Goes("fix");
        Assert.Null(_records.Get(Thing.Branch(Repository, "fix")));
        Assert.Null(_records.Get(Thing.Worktree(Tree("fix"))));
    }

    [Fact]
    public async Task A_second_folder_somebody_made_for_the_branch_keeps_it()
    {
        var tree = await Merged();
        await Git(Checkout, "worktree", "remove", tree);
        // Git's record has seconds.
        await Task.Delay(TimeSpan.FromSeconds(3));
        await Git(Checkout, "worktree", "add", "-q", tree, "bl/one");
        await Stays(MergedVerdict.Unproven, "whose its folder is");
        _claim = (_, _) => BranchClaim.Ended with { Folders = [tree] };
        await Goes();
    }

    [Fact]
    public async Task A_branch_somebody_switched_to_meanwhile_is_not_taken_from_under_their_folder()
    {
        var tree = await Merged();
        var tip = await Git(tree, "rev-parse", "HEAD");
        await Git(Checkout, "worktree", "remove", tree);
        await Git(Checkout, "checkout", "-q", "bl/one");
        Assert.Equal(RemovalStep.Branch, (await new WorktreeRemoval(Repository) { Branch = "bl/one", Tip = tip }.RemoveAsync(null, CancellationToken.None))?.Step);
        Assert.Equal(tip, await Git(Checkout, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task What_came_into_the_folder_after_it_was_judged_keeps_it()
    {
        var tree = await Merged();
        var left = await new WorktreeRemoval(Repository) { Path = tree, WhyKept = at => Task.FromResult<string?>(Directory.Exists(tree) ? null : "keys") }.RemoveAsync(null, CancellationToken.None);
        Assert.Equal((RemovalStep.Worktree, "keys"), (left!.Step, left.Printed));
        Assert.Equal("", await Git(tree, "status", "--porcelain"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_the_remote_keeps_is_not_asked_for_again(bool pushedTo)
    {
        var tree = await Merged();
        if (pushedTo)
        {
            await Git(_temp.Path, "clone", "-q", "-b", "bl/one", Remote, Under("theirs"));
            await Git(Under("theirs"), "commit", "-q", "--allow-empty", "-m", "theirs");
            await Git(Under("theirs"), "push", "-q", "origin", "bl/one");
        }
        else await Git(Remote, "config", "receive.denyDeletes", "true");
        Assert.Equal(1, await Tidy());
        Assert.False(Directory.Exists(tree) || await IsHere("bl/one"));
        Assert.True(await IsThere("bl/one"));
        Assert.NotNull(_drops.Merged().Single().GoneAt);
        Assert.Null(_drops.Merged().Single().Pushed);
        Assert.Equal(0, await Tidy());
        Assert.Contains("did not go", Finding().Why);
    }

    [Fact]
    public async Task Bringing_back_what_still_waits_for_its_remote_can_be_cut_off_and_asked_again()
    {
        var tree = await Merged();
        Directory.Move(Remote, Under("away"));
        await Tidy();
        var id = _drops.Merged().Single().Id;
        // Git can't make a worktree: the branch is back by then.
        var entries = Path.Combine(Repository, "worktrees");
        if (Directory.Exists(entries)) Directory.Delete(entries, recursive: true);
        await File.WriteAllTextAsync(entries, "");
        Assert.Equal(BranchLedger.UndoOutcome.Failed, await _ledger.UndoAsync(id, CancellationToken.None));
        Assert.True(await IsHere("bl/one"));
        File.Delete(entries);
        Directory.Move(Under("away"), Remote);
        _time.Advance(BranchLedger.AwayFor);
        Assert.Equal(0, await Tidy());
        Assert.Equal(BranchLedger.UndoOutcome.Done, await _ledger.UndoAsync(id, CancellationToken.None));
        Assert.True(Directory.Exists(tree) && await IsThere("bl/one"));
    }

    [Fact]
    public async Task What_is_made_in_a_folder_after_its_item_ended_or_taken_from_somebody_is_not_the_items()
    {
        var tree = await Merged();
        await Git(Checkout, "push", "-q", "origin", "main:refs/heads/theirs", "main:refs/heads/theirs-too", "main:refs/heads/develop");
        await Git(_temp.Path, "clone", "-q", Remote, Under("colleague"));
        await Git(Under("colleague"), "push", "-q", "origin", "HEAD:refs/heads/detour");
        var began = DateTime.UtcNow.AddMinutes(-1);
        await Git(tree, "fetch", "-q", "origin");
        await Git(tree, "checkout", "-q", "theirs");
        await Git(tree, "checkout", "-q", "-b", "other-name", "origin/theirs-too");
        await Git(tree, "checkout", "-q", "develop");
        await Git(tree, "checkout", "-q", "--detach", "origin/detour");
        await Git(tree, "checkout", "-q", "-b", "detour");
        await Git(tree, "checkout", "-q", "-b", "from-base", "origin/develop");
        await Git(tree, "checkout", "-q", "-b", "pushed", "origin/main");
        await Git(tree, "push", "-q", "-u", "origin", "pushed");
        await Git(tree, "checkout", "-q", "-b", "from-main", "origin/main");
        await Git(tree, "checkout", "-q", "-b", "own");
        await Task.Delay(TimeSpan.FromSeconds(3));
        var ended = DateTime.UtcNow.AddSeconds(-1.5);
        await Git(tree, "checkout", "-q", "-b", "after");
        Assert.Equal(["from-base", "from-main", "own", "pushed"], (await BranchReader.MadeInAsync(tree, began, ended, "develop", b => b == "bl/one", CancellationToken.None))!.Order());
    }

    [Fact]
    public async Task A_branch_that_came_with_the_clone_is_somebodys_also_after_a_push_from_here()
    {
        await Merged();
        await Git(Checkout, "push", "-q", "origin", "main:refs/heads/theirs");
        var clone = Under("clone");
        await Git(_temp.Path, "clone", "-q", Remote, clone);
        var began = DateTime.UtcNow.AddMinutes(-1);
        foreach (var (name, from) in new[] { ("theirs", "origin/theirs"), ("mine", "origin/main") })
        {
            await Git(clone, "checkout", "-q", "--detach", from);
            await Git(clone, "checkout", "-q", "-b", name);
            await Git(clone, "commit", "-q", "--allow-empty", "-m", name);
            await Git(clone, "push", "-q", "origin", name);
        }
        Assert.Equal(["mine"], (await BranchReader.MadeInAsync(clone, began, DateTime.UtcNow.AddSeconds(1), null, _ => false, CancellationToken.None))!);
    }

    [Fact]
    public async Task A_remote_that_does_not_answer_holds_up_neither_the_others_nor_the_way_back()
    {
        var tree = await Merged();
        await Merged("bl/two");
        Directory.Move(Remote, Under("away"));
        Assert.Equal(0, await Tidy());
        var record = _drops.Merged().Single();
        Assert.Null(record.GoneAt);
        // Nothing more is begun while the remote is away.
        var other = record.Branch == "bl/one" ? "bl/two" : "bl/one";
        Assert.Contains("once its remote answers", Finding(other).Why);
        Assert.True(Directory.Exists(Tree(other)));

        Assert.Equal(BranchLedger.UndoOutcome.Done, await _ledger.UndoAsync(record.Id, CancellationToken.None));
        Assert.True(_drops.Merged().Single().NotPushedBack && Directory.Exists(Tree(record.Branch)));
        Directory.Move(Under("away"), Remote);
        Assert.Equal(BranchLedger.UndoOutcome.Done, await _ledger.UndoAsync(record.Id, CancellationToken.None));
        Assert.False(_drops.Merged().Single().NotPushedBack);
        _time.Advance(BranchLedger.AwayFor);
        await Goes(other);
        Assert.True(Directory.Exists(Tree(record.Branch)) && await IsThere(record.Branch));
    }

    [Fact]
    public async Task Nobody_goes_on_with_it_while_it_is_removed()
    {
        var tree = await Merged();
        _claim = (_, _) => BranchClaim.Ended with { Hold = () => null };
        await Stays(MergedVerdict.Stays, "has just gone on");
        var held = new List<bool>();
        _claim = (_, _) => BranchClaim.Ended with { Hold = () => { held.Add(Directory.Exists(tree)); return new Held(() => held.Add(Directory.Exists(tree))); } };
        await Goes();
        Assert.Equal([true, false], held);
    }

    private sealed class Held(Action release) : IDisposable { public void Dispose() => release(); }

    [Fact]
    public async Task The_mode_and_the_limit_hold()
    {
        await Merged("bl/a");
        await Merged("bl/b");
        await _ledger.Merged.SetModeAsync(HostDutyMode.Off);
        Assert.Equal(0, await Tidy());
        Assert.Empty(_ledger.Merged.Found);
        await _ledger.Merged.SetModeAsync(HostDutyMode.Report);
        Assert.Equal(0, await Tidy());
        Assert.Equal([MergedVerdict.Due, MergedVerdict.Due], _ledger.Merged.Found.Select(f => f.Verdict));
        Assert.Empty(_drops.Merged());

        await _ledger.Merged.SetModeAsync(HostDutyMode.Auto);
        await _ledger.Merged.SetLimitAsync(1);
        Assert.Equal(1, await Tidy());
        Assert.Contains("next run", Assert.Single(_ledger.Merged.Found).Why);
        Assert.Equal(1, await Tidy());
        Assert.Empty(_ledger.Merged.Found);
    }

    [Fact]
    public async Task What_can_not_be_put_on_record_stays()
    {
        await Merged();
        await File.WriteAllTextAsync(Under("drops"), "");
        Assert.Equal(0, await Tidy());
        Assert.True(Directory.Exists(Tree("bl/one")) && await IsHere("bl/one") && await IsThere("bl/one"));
        File.Delete(Under("drops"));
        Assert.Equal(1, await Tidy());
    }

    [Fact]
    public async Task What_was_squashed_comes_back_with_its_own_commits_and_stays()
    {
        var tree = await Merged();
        // Main has the change and not the commit, and git has forgotten that once the branch is gone.
        await Git(Checkout, "reset", "-q", "--hard", "HEAD^1");
        await Git(Checkout, "merge", "-q", "--squash", "bl/one");
        await Git(Checkout, "commit", "-q", "-m", "one (#1)");
        await Git(Checkout, "push", "-q", "--force", "origin", "main");
        var tip = await Git(tree, "rev-parse", "HEAD");
        Assert.Equal(1, await Tidy());
        await Git(Checkout, "reflog", "expire", "--expire=now", "--all");
        await Git(Checkout, "gc", "-q", "--prune=now");

        var id = _drops.Merged().Single().Id;
        Assert.Equal(BranchLedger.UndoOutcome.Done, await _ledger.UndoAsync(id, CancellationToken.None));
        Assert.Equal((tip, tip, "work\n"), (await Git(tree, "rev-parse", "HEAD"), await Git(Remote, "rev-parse", "bl/one"), await File.ReadAllTextAsync(Path.Combine(tree, "bl-one.txt"))));
        Assert.Equal(0, await Tidy());
        Assert.True(Directory.Exists(tree) && await IsThere("bl/one"));
        // Also once it was gone on with, and that is merged.
        await Git(tree, "commit", "-q", "--allow-empty", "-m", "on");
        await Git(Checkout, "merge", "-q", "--no-ff", "bl/one", "-m", "again");
        await Git(Checkout, "push", "-q", "origin", "main");
        Assert.Equal(0, await Tidy());
        Assert.Contains("brought back", Finding().Why);
        await Git(tree, "reset", "-q", "--hard", tip);
        // Asked twice, it is the same.
        Assert.Equal(BranchLedger.UndoOutcome.Done, await _ledger.UndoAsync(id, CancellationToken.None));
    }

    [Fact]
    public async Task Bringing_back_overwrites_nothing()
    {
        var tree = await Merged();
        Assert.Equal(1, await Tidy());
        var id = _drops.Merged().Single().Id;
        Directory.CreateDirectory(tree);
        Assert.Equal(BranchLedger.UndoOutcome.FolderTaken, await _ledger.UndoAsync(id, CancellationToken.None));
        Directory.Delete(tree);
        await Git(Checkout, "branch", "bl/one", "main");
        Assert.Equal(BranchLedger.UndoOutcome.Moved, await _ledger.UndoAsync(id, CancellationToken.None));
        Assert.Equal(await Git(Checkout, "rev-parse", "main"), await Git(Checkout, "rev-parse", "bl/one"));
        Assert.Equal(BranchLedger.UndoOutcome.NotFound, await _ledger.UndoAsync("merged_none", CancellationToken.None));
    }

    /// <summary>On Windows a file that is open stops a removal halfway; on Linux the host is asked who has it open.</summary>
    [SkippableTheory]
    [InlineData(FileShare.Read)]
    [InlineData(FileShare.ReadWrite | FileShare.Delete)]
    public async Task A_file_that_is_open_keeps_the_folder_whole_on_Windows(FileShare share)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "a removal is not stopped by an open file elsewhere");
        var tree = await Merged();
        Directory.CreateDirectory(Path.Combine(tree, "out"));
        var file = Path.Combine(tree, "out", "app.log");
        await File.WriteAllTextAsync(file, "x");
        using (new FileStream(file, FileMode.Open, FileAccess.Read, share))
        {
            await Stays(MergedVerdict.Stays, "open");
            // Opened after it was looked at, it stops the removal before anything is gone.
            var tip = await Git(tree, "rev-parse", "HEAD");
            var left = await new WorktreeRemoval(Repository) { Path = tree, Branch = "bl/one", Tip = tip }.RemoveAsync(null, CancellationToken.None);
            if (left is not null) Assert.Equal((RemovalStep.Worktree, true), (left.Step, File.Exists(file)));
        }
        if (Directory.Exists(tree)) await Goes();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_removal_that_was_cut_off_is_put_back_or_ended(bool decided)
    {
        var tree = await Merged();
        Directory.Move(tree, tree + WorktreeRemoval.Aside);
        if (decided) File.Delete(Path.Combine(tree + WorktreeRemoval.Aside, ".git"));
        Assert.Null(await new WorktreeRemoval(Repository) { Path = tree }.SettleAsync());
        Assert.False(Directory.Exists(tree + WorktreeRemoval.Aside));
        Assert.Equal(!decided, Directory.Exists(tree));
        if (!decided) Assert.Equal("", await Git(tree, "status", "--porcelain"));
    }

    [Fact]
    public async Task The_settings_outlive_the_server_and_the_environment_goes_before_the_mode()
    {
        var file = Under("settings.json");
        using (var first = new MergedCleanup(file, _time))
        {
            Assert.Equal((HostDutyMode.Auto, MergedCleanup.DefaultLimit), (first.Mode, first.Limit));
            await first.SetModeAsync(HostDutyMode.Report);
            await first.SetLimitAsync(3);
            await first.SetKeepFilesAsync(["*.mine"]);
        }
        using (var second = new MergedCleanup(file, _time))
        {
            Assert.Equal((HostDutyMode.Report, 3, "*.mine"), (second.Mode, second.Limit, Assert.Single(second.KeepFiles)));
            await second.SetKeepFilesAsync([]);
            Assert.Equal(MergedCleanup.DefaultKeepFiles, second.KeepFiles);
        }
        using var pinned = new MergedCleanup(file, _time, envMode: "off");
        Assert.Equal((HostDutyMode.Off, true, 3), (pinned.Mode, pinned.PinnedByEnvironment, pinned.Limit));
        Assert.False(await pinned.SetModeAsync(HostDutyMode.Auto));
    }

    private async Task<JsonElement> AskAsync(string method, object args, bool terminal = false)
    {
        var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        if (terminal) client.MarkProcessCaller();
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, method, args))!;
        await new MergedCleanupRpcHandler(_ledger).HandleAsync(method, client, request, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        return JsonDocument.Parse(output.ToArray()).RootElement.Clone();
    }

    private static string? Reason(JsonElement answer) => answer.GetProperty("error").GetProperty("data").GetProperty("reason").GetString();

    [Fact]
    public async Task A_terminal_may_only_look()
    {
        await Merged();
        await Tidy();
        var id = _drops.Merged().Single().Id;
        foreach (var (method, args) in new (string, object)[] { (MergedCleanupRpcHandler.UndoMethod, new { id }), (MergedCleanupRpcHandler.SettingMethod, new { mode = "off" }), (MergedCleanupRpcHandler.SettingMethod, new { keepFiles = Array.Empty<string>() }) })
            Assert.Equal("terminal-refused", Reason(await AskAsync(method, args, terminal: true)));
        Assert.Equal(HostDutyMode.Auto, _ledger.Merged.Mode);
        var record = (await AskAsync(MergedCleanupRpcHandler.ListMethod, new { }, terminal: true)).GetProperty("result").GetProperty("records")[0];
        Assert.Equal((id, "gone", true, Checkout), (record.GetProperty("id").GetString(), record.GetProperty("state").GetString(), record.GetProperty("pushed").GetBoolean(), record.GetProperty("repository").GetString()));

        Assert.Equal("broughtBack", (await AskAsync(MergedCleanupRpcHandler.UndoMethod, new { id })).GetProperty("result").GetProperty("record").GetProperty("state").GetString());
        Assert.Equal("not-found", Reason(await AskAsync(MergedCleanupRpcHandler.UndoMethod, new { id = "merged_x" })));
    }

    [Fact]
    public async Task A_setting_changes_whole_or_not_at_all()
    {
        foreach (var args in new object[] { new { mode = "sometimes" }, new { mode = "off", limit = 0 }, new { limit = "3" }, new { limit = MergedCleanup.MostLimit + 1 }, new { mode = "off", keepFiles = "x" }, new { keepFiles = new[] { "a/b" } }, new { keepFiles = new[] { "" } } })
            Assert.Equal("bad-request", Reason(await AskAsync(MergedCleanupRpcHandler.SettingMethod, args)));
        Assert.Equal((HostDutyMode.Auto, MergedCleanup.DefaultLimit), (_ledger.Merged.Mode, _ledger.Merged.Limit));
        var now = (await AskAsync(MergedCleanupRpcHandler.SettingMethod, new { mode = "report", limit = 5, keepFiles = new[] { "*.mine" } })).GetProperty("result");
        Assert.Equal(("report", 5, "*.mine"), (now.GetProperty("mode").GetString(), now.GetProperty("limit").GetInt32(), now.GetProperty("keepFiles")[0].GetString()));
    }
}
