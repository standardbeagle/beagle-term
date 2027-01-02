using System.Collections.Concurrent;
using BeagleTerm.Capabilities;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// When the session of a finished item closes itself (docs/design/backlog/DESIGN.md §5.4), over a real repository. What each reason does is the model's
/// (tests/Statewalk/models/backlog-close.kdl); here are the steps between the look and the end (models/checked/backlog-close-race.kdl), what
/// git and GitHub can't tell, and what the item keeps.
/// </summary>
public sealed class BacklogCloseTests : IDisposable
{
    private const string Project = "folder:/app";
    private readonly TestTempDir _temp = TestTempDir.Create("close");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly HashSet<string> _live = [];
    private readonly List<(bool Done, string Why)> _leases = [];
    private readonly List<string> _ended = [];
    private GitHubWork? _requests = new(GitHubWorkStates.Ok);
    private BacklogTerminalFacts? _facts = new(0, false, false, "m1", "Merged as #7.");
    private bool _works;
    /// <summary>The branches the agent in a terminal was seen on.</summary>
    private readonly Dictionary<string, string[]> _seenOn = [];
    /// <summary>What happens while git and GitHub are asked.</summary>
    private Action? _meanwhile;
    /// <summary>Nobody else works in the project's own folder, so the agent does.</summary>
    private bool _inCheckout;
    /// <summary>What happens when the terminal is looked at.</summary>
    private Action? _onFacts;
    /// <summary>What the terminal says when it is told to end: true, it ended.</summary>
    private Func<bool> _mayEnd = () => true;

    public void Dispose() => _temp.Dispose();

    private string Checkout => Path.Combine(_temp.Path, "app");

    private static async Task<string> Git(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunCappedAsync("git",
            ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args], CancellationToken.None,
            new ProcessRunner.Options { Timeout = TimeSpan.FromSeconds(60), NullStandardInput = true });
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout.Trim();
    }

    private async Task<BacklogService> NewService(string? db = null)
    {
        if (!Directory.Exists(Checkout))
        {
            Directory.CreateDirectory(Checkout);
            await Git(Checkout, "init", "-q", "-b", "main");
            await Git(Checkout, "commit", "-q", "--allow-empty", "-m", "first");
        }
        var main = new BacklogMain(_time);
        BacklogService service = null!;
        service = new BacklogService(new BacklogStore(db), _time, maxRunning: 6)
        {
            NudgeOnChange = false, InstanceId = "d1", ProjectRoot = _ => Checkout, IsLive = _live.Contains,
            AgentFolders = () => _inCheckout ? [] : [Checkout], Worktrees = new GitBacklogWorktrees(), Main = main,
            Branches = new BranchLedger(main, new BranchDrops(Path.Combine(_temp.Path, "drops"), _time), _time)
            {
                FoldersOf = _ => [Checkout], RequestsOf = (_, _) => { _meanwhile?.Invoke(); return Task.FromResult(_requests); },
            },
            BranchesOf = item => _seenOn.GetValueOrDefault(item.ProcessId ?? "", []),
            FactsOf = pid => _live.Contains(pid) ? new BacklogAgentFacts(_works ? "working" : "ready", OwnWord: true, TurnEnded: !_works, WakeUps: 0, Asked: false) : null,
            CloseFactsOf = pid => { _onFacts?.Invoke(); return _live.Contains(pid) ? _facts : null; },
            CloseTerminal = (pid, _) =>
            {
                if (!_mayEnd()) return Task.FromResult(false);
                _live.Remove(pid);
                _ended.Add(pid);
                service.OnExited(pid, 129);
                return Task.FromResult(true);
            },
            Claim = (_, _) => Task.FromResult(new BacklogClaim(new BacklogLease("me", null, null, 60, _time.GetUtcNow().UtcDateTime, null, BacklogLease.Held))),
            LeaseEnded = (_, done, why) => _leases.Add((done, why)),
            Start = (item, _, _, _) =>
            {
                _live.Add("p-" + item.Id);
                return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
            },
        };
        return service;
    }

    /// <summary>A running item in a worktree of its own, whose agent has finished its turn and been quiet for the grace.</summary>
    private async Task<BacklogItem> Finished(BacklogService s, bool commit = false)
    {
        var id = s.Add(new BacklogService.AddRequest(Project, "app", BacklogAgents.Claude, "do it", "work", null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        await s.TickAsync(CancellationToken.None);
        var item = s.Store.Get(id)!;
        Assert.Equal(_inCheckout, item.Worktree is null);
        s.Runs(item.ProcessId!, "c-1");
        if (commit) await Commit(item);
        await s.TickAsync(CancellationToken.None);
        _time.Advance(BacklogService.IdleGrace);
        await s.TickAsync(CancellationToken.None);
        return s.Store.Get(id)!;
    }

    private static Task Commit(BacklogItem item) => Commit(item.Worktree!.Path);

    /// <summary>With a file in it: an empty commit holds no work that main could lack.</summary>
    private static async Task Commit(string folder)
    {
        await File.WriteAllTextAsync(Path.Combine(folder, "work.txt"), "work\n");
        await Git(folder, "add", "work.txt");
        await Git(folder, "commit", "-q", "-m", "work");
    }

    private async Task<BacklogItem> Look(BacklogService s, BacklogItem item)
    {
        _time.Advance(TimeSpan.FromMinutes(2));
        await s.TickAsync(CancellationToken.None);
        await s.CloseFinishedAsync(CancellationToken.None);
        return s.Store.Get(item.Id)!;
    }

    private static void KeptFor(BacklogKeepsOpen by, BacklogItem item)
    {
        Assert.Equal(BacklogStates.Running, item.State);
        Assert.Equal((BacklogCloseStep.KeptOpen, by), (item.Close!.Step, item.Close.Keeps!.By));
    }

    [Fact]
    public async Task It_closes_once_its_work_is_merged_and_keeps_what_reopens_it()
    {
        using var s = await NewService();
        var item = await Finished(s, commit: true);
        var now = await Look(s, item);
        KeptFor(BacklogKeepsOpen.Work, now);
        Assert.Contains("1 commit is on " + item.Worktree!.Branch, now.Close!.Text);

        // As a squash: another commit, with the same change.
        await Git(Checkout, "merge", "-q", "--squash", item.Worktree.Branch);
        await Git(Checkout, "commit", "-q", "-m", "work (#7)");
        now = await Look(s, item);
        await s.CleanupsSettled();
        now = s.Store.Get(now.Id)!;
        Assert.Equal((BacklogStates.Finished, BacklogCloseStep.Closed), (now.State, now.Close!.Step));
        // The program was ended by a signal, which says nothing of the work.
        Assert.True(now is { Succeeded: true, ExitCode: null, Conversation: "c-1", LastMessage: "Merged as #7.", RanIn: not null });
        Assert.Equal((true, "its session was closed"), Assert.Single(_leases));
    }

    [Fact]
    public async Task It_closes_once_its_request_was_merged_into_another_branch_and_not_for_one_that_is_unread()
    {
        using var s = await NewService();
        var item = await Finished(s, commit: true);
        await Git(Checkout, "branch", "-q", "trial");
        var merged = new GitHubWork(GitHubWorkStates.Ok, DefaultBranch: "main")
        {
            Merged = [new(7, "work", item.Worktree!.Branch, null, 0, _time.GetUtcNow().ToUnixTimeMilliseconds(), false) { Base = "trial", HeadCommit = await Git(item.Worktree.Path, "rev-parse", "HEAD") }],
        };
        _requests = merged with { State = GitHubWorkStates.Error };
        KeptFor(BacklogKeepsOpen.Work, await Look(s, item));
        _requests = merged;
        Assert.Equal((BacklogStates.Finished, BacklogCloseStep.Closed), await Look(s, item) is var now ? (now.State, now.Close!.Step) : default);
    }

    [Fact]
    public async Task A_file_nobody_committed_keeps_it_open()
    {
        using var s = await NewService();
        var item = await Finished(s);
        await File.WriteAllTextAsync(Path.Combine(item.Worktree!.Path, "notes.txt"), "x");
        KeptFor(BacklogKeepsOpen.Work, await Look(s, item));
        Assert.Empty(_ended);
    }

    [Fact]
    public async Task A_branch_it_made_in_its_folder_counts_too()
    {
        using var s = await NewService();
        var item = await Finished(s);
        await Git(item.Worktree!.Path, "checkout", "-q", "-b", "fix/other");
        await Commit(item);
        var now = await Look(s, item);
        KeptFor(BacklogKeepsOpen.Work, now);
        Assert.Contains("fix/other", now.Close!.Text);
    }

    /// <summary>Left again within one turn: it was never seen there, and git has it on record, whatever became of the names.</summary>
    [Theory]
    [InlineData("left", "fix/a")]
    [InlineData("renamed", "fix/b")]
    [InlineData("moved", "fix/a")]
    [InlineData("detached", "on no branch")]
    public async Task What_it_committed_in_its_folder_and_left_keeps_it_open(string how, string says)
    {
        using var s = await NewService();
        var item = await Finished(s);
        var (tree, own) = (item.Worktree!.Path, item.Worktree.Branch);
        if (how is "left" or "renamed") await Git(tree, "checkout", "-q", "-b", "fix/a");
        if (how == "detached") await Git(tree, "checkout", "-q", "--detach");
        await Commit(tree);
        if (how == "moved") await Git(tree, "checkout", "-q", "-b", "fix/a");
        await Git(tree, "checkout", "-q", own);
        if (how == "moved") await Git(tree, "reset", "-q", "--hard", "main");
        if (how == "renamed") await Git(tree, "branch", "-m", "fix/a", "fix/b");
        // Known, not guessed: it holds for longer than a guess.
        _time.Advance(BacklogService.GuessHolds);
        var now = await Look(s, item);
        KeptFor(BacklogKeepsOpen.Work, now);
        Assert.Contains(says, now.Close!.Text);
    }

    /// <summary>An older version of what is on its branch now, or on main, is no work of its own.</summary>
    [Fact]
    public async Task What_it_amended_and_brought_to_main_keeps_nothing_open()
    {
        using var s = await NewService();
        var item = await Finished(s);
        var tree = item.Worktree!.Path;
        await Git(tree, "checkout", "-q", "-b", "fix/a");
        await Commit(tree);
        await Git(tree, "checkout", "-q", item.Worktree.Branch);
        await Git(tree, "checkout", "-q", "fix/a");
        await File.WriteAllTextAsync(Path.Combine(tree, "work.txt"), "better\n");
        await Git(tree, "commit", "-q", "-a", "--amend", "-m", "better");
        await Git(tree, "checkout", "-q", item.Worktree.Branch);
        await Git(Checkout, "merge", "-q", "--ff-only", "fix/a");
        _time.Advance(BacklogService.GuessHolds);
        Assert.Equal(BacklogStates.Finished, (await Look(s, item)).State);
        await s.CleanupsSettled();
    }

    /// <summary>The user goes on in the folder the agent worked in.</summary>
    [Fact]
    public async Task In_the_projects_own_folder_a_branch_it_was_not_seen_on_keeps_it_open_only_for_a_time()
    {
        _inCheckout = true;
        using var s = await NewService();
        var item = await Finished(s);
        await Git(Checkout, "checkout", "-q", "-b", "mine");
        await Commit(Checkout);
        KeptFor(BacklogKeepsOpen.Work, await Look(s, item));
        await Git(Checkout, "checkout", "-q", "main");
        KeptFor(BacklogKeepsOpen.Work, await Look(s, item));
        _time.Advance(BacklogService.GuessHolds);
        Assert.Equal(BacklogStates.Finished, (await Look(s, item)).State);
    }

    [Fact]
    public async Task A_branch_it_only_looked_at_keeps_nothing_open()
    {
        using var s = await NewService();
        await Git(Checkout, "checkout", "-q", "-b", "theirs");
        await Commit(Checkout);
        await Git(Checkout, "checkout", "-q", "main");
        var item = await Finished(s);
        await Git(item.Worktree!.Path, "checkout", "-q", "-b", "review", "theirs~1");
        await Git(item.Worktree.Path, "merge", "-q", "--ff-only", "theirs");
        await Git(item.Worktree.Path, "checkout", "-q", "theirs");
        await Git(item.Worktree.Path, "checkout", "-q", item.Worktree.Branch);
        _time.Advance(BacklogService.GuessHolds);
        Assert.Equal(BacklogStates.Finished, (await Look(s, item)).State);
        await s.CleanupsSettled();
    }

    /// <summary>Nobody records who made a worktree: whose it is can't be told, so it holds no session, and is in the project's list.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_branch_whose_owner_can_not_be_told_keeps_nothing_open_and_is_listed(bool proposed)
    {
        using var s = await NewService();
        var item = await Finished(s);
        await Beside(item.Worktree!.Path, "fix/a");
        if (proposed) _requests = OpenRequest("fix/a");
        Assert.Equal(BacklogStates.Finished, (await Look(s, item)).State);
        await s.CleanupsSettled();
        Assert.Contains((await s.Branches!.LookAsync(Project, CancellationToken.None)).NotOnMain, b => b.Facts is { Name: "fix/a", Commits: 1 });
    }

    /// <summary>Two agents at once in one repository: each is held by what is named for its own item, and by nothing of the other's.</summary>
    [Theory]
    [InlineData("made", false)]
    [InlineData("made", true)]
    [InlineData("seen", false)] // the first agent had a look at it, in the other's folder
    [InlineData("stood", false)] // or had it in its own folder for a while
    public async Task A_branch_named_for_another_item_holds_that_ones_session_alone(string how, bool proposed)
    {
        using var s = await NewService();
        var (item, other) = (await Finished(s), await Finished(s));
        var diag = other.Worktree!.Branch + "-diag2";
        await Beside(other.Worktree.Path, diag);
        if (how == "seen") _seenOn[item.ProcessId!] = [diag];
        if (how == "stood")
        {
            await Git(Checkout, "worktree", "remove", Path.Combine(_temp.Path, "beside"));
            await Git(item.Worktree!.Path, "checkout", "-q", diag);
        }
        if (proposed) _requests = OpenRequest(diag);
        Assert.Equal(BacklogStates.Finished, (await Look(s, item)).State);
        // Known by its name, not guessed: it holds for longer than a guess.
        _time.Advance(BacklogService.GuessHolds);
        var held = await Look(s, other);
        KeptFor(proposed ? BacklogKeepsOpen.Request : BacklogKeepsOpen.Work, held);
        if (!proposed) Assert.Contains("1 commit is on " + diag, held.Close!.Text);
        await s.CleanupsSettled();
    }

    [Fact]
    public async Task What_waits_for_a_finished_item_starts_whatever_another_agent_has_left()
    {
        using var s = await NewService();
        var (item, other) = (await Finished(s), await Finished(s));
        s.Configure(new BacklogSettings(PlansFirst: true, MaxRunning: 6));
        var next = s.Add(new BacklogService.AddRequest(Project, "app", BacklogAgents.Claude, "do it", "next", null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        var now = _time.GetUtcNow().UtcDateTime;
        var plan = new WorkPlan { Revision = 0, Summary = "x", Touches = ["src/one"], CheckedCommit = await Git(Checkout, "rev-parse", "HEAD"), CheckedAt = now, WrittenBy = "agent", WrittenAt = now };
        s.Store.Put(item with { Plan = plan });
        Assert.Null(s.SetPlan(next, plan with { Touches = [], ChangesNothing = true, DependsOn = [item.Id] }, 0).Problem);
        var diag = other.Worktree!.Branch + "-diag2";
        await Beside(other.Worktree.Path, diag);
        _seenOn[item.ProcessId!] = [diag];
        Assert.Equal(BacklogStates.Entered, s.Store.Get(next)!.State);

        await Look(s, item);
        await s.CleanupsSettled();
        // As a daemon without this rule recorded it: nobody follows that branch for this item any more.
        s.Store.Put(s.Store.Get(item.Id)! with { BranchTips = new Dictionary<string, string> { [diag] = await Git(Checkout, "rev-parse", diag) } });
        await s.WatchAsync(CancellationToken.None);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Finished, BacklogLanding.Landed), (s.Store.Get(item.Id)!.State, s.Store.Get(item.Id)!.Landing));
        Assert.Equal(BacklogStates.Running, s.Store.Get(next)!.State);
    }

    /// <summary>A branch an agent has just made for its item has no commit yet, which is not the same as merged. One that only looks like an item's is nobody's here.</summary>
    [Fact]
    public async Task A_new_branch_named_for_an_item_at_work_is_not_tidied_away()
    {
        using var s = await NewService();
        var item = await Finished(s);
        await Git(Checkout, "branch", item.Worktree!.Branch + "-next");
        await Git(Checkout, "branch", "bl/0123456789");
        await s.FollowBranchesAsync(Project, "app", CancellationToken.None);
        Assert.Equal(new[] { "bl/0123456789", item.Worktree.Branch, item.Worktree.Branch + "-next" }.Order(StringComparer.Ordinal), (await Git(Checkout, "for-each-ref", "--format=%(refname:short)", "refs/heads/bl")).Split('\n'));
    }

    /// <summary>With its own folder gone, the only one left to read is the user's: what they do there is not the agent's.</summary>
    [Fact]
    public async Task With_its_worktree_gone_what_the_user_does_in_theirs_keeps_nothing_open()
    {
        using var s = await NewService();
        var item = await Finished(s);
        await Git(Checkout, "worktree", "remove", item.Worktree!.Path);
        await Git(Checkout, "checkout", "-q", "-b", "mine");
        await Commit(Checkout);
        Assert.Equal(BacklogStates.Finished, (await Look(s, item)).State);
        await s.CleanupsSettled();
    }

    [Theory]
    [InlineData("bl/0a1b2c3d4e", true)]
    [InlineData("bl/0a1b2c3d4e-diag2", true)]
    [InlineData("bl/0a1b2c3d4e/diag", true)]
    [InlineData("bl/0a1b2c3d4ef", false)]
    [InlineData("bl/ffffffffff-0a1b2c3d4e", false)]
    [InlineData("fix/0a1b2c3d4e", false)]
    public void A_branch_is_named_for_the_item_whose_id_it_begins_with(string branch, bool its) =>
        Assert.Equal(its, BacklogBranchName.IsFor(branch, "bl_0a1b2c3d4e"));

    /// <summary>A branch with one commit, in a worktree outside the usual folder.</summary>
    private async Task Beside(string from, string branch)
    {
        var tree = Path.Combine(_temp.Path, "beside");
        await Git(from, "worktree", "add", "-q", "-b", branch, tree);
        await Commit(tree);
    }

    private GitHubWork OpenRequest(string branch) => new(GitHubWorkStates.Ok, PullRequestsTotal: 1)
    {
        PullRequests = [new GitHubPullRequest(7, "work", "https://example.com/7", null, false, 0, _time.GetUtcNow().ToUnixTimeMilliseconds(), branch, "", false,
            "yes", null, [], new GitHubChecks("passed", 1, 0, 0, 0, 0, [], []), null, [])],
    };

    /// <summary>What the user works on in their own folder meanwhile is not the agent's.</summary>
    [Fact]
    public async Task What_the_user_leaves_in_the_projects_own_folder_keeps_nothing_open()
    {
        using var s = await NewService();
        var item = await Finished(s);
        await Git(Checkout, "checkout", "-q", "-b", "mine");
        await Commit(Checkout);
        // Left again: it has no folder any more, and nobody was seen on it.
        await Git(Checkout, "checkout", "-q", "main");
        await File.WriteAllTextAsync(Path.Combine(Checkout, "notes.txt"), "x");
        Assert.Equal(BacklogStates.Finished, (await Look(s, item)).State);
        await s.CleanupsSettled();
    }

    [Fact]
    public async Task One_that_settles_the_old_branches_stays_open_while_one_is_left_or_only_proposed()
    {
        using var s = await NewService();
        await Git(Checkout, "branch", "old");
        await Git(Checkout, "worktree", "add", "-q", Path.Combine(_temp.Path, "old"), "old");
        await Commit(Path.Combine(_temp.Path, "old"));
        _time.Advance(BranchRule.DefaultQuiet + TimeSpan.FromHours(1));
        Assert.Single((await s.Branches!.LookAsync(Project, CancellationToken.None)).Leftovers);
        Assert.Equal(BacklogService.Outcome.Done, s.SettleBranches(Project, "app").Outcome);
        await s.TickAsync(CancellationToken.None);
        var item = Assert.Single(s.Store.List());
        Assert.Equal(["old"], item.ToSettle!);
        s.Runs(item.ProcessId!, "c-1");
        await s.TickAsync(CancellationToken.None);
        _time.Advance(BacklogService.IdleGrace);
        await s.TickAsync(CancellationToken.None);
        KeptFor(BacklogKeepsOpen.Work, await Look(s, item));

        // Proposed, so it is no leftover any more, and nobody saw the agent there.
        _requests = new GitHubWork(GitHubWorkStates.Ok, PullRequestsTotal: 1)
        {
            PullRequests = [new GitHubPullRequest(7, "old", "https://example.com/7", null, false, 0, _time.GetUtcNow().ToUnixTimeMilliseconds(), "old", "", false,
                "yes", null, [], new GitHubChecks("passed", 1, 0, 0, 0, 0, [], []), null, [])],
        };
        KeptFor(BacklogKeepsOpen.Request, await Look(s, item));
        // It had a look at one that another agent works on, which is not among those it was sent for.
        await Beside(Checkout, "bl/0123456789-live");
        await Git(Checkout, "merge", "-q", "--ff-only", "old");
        await File.WriteAllTextAsync(Path.Combine(_temp.Path, "beside", "more.txt"), "x");
        File.SetLastWriteTimeUtc(Path.Combine(_temp.Path, "beside", "more.txt"), _time.GetUtcNow().UtcDateTime);
        _seenOn[item.ProcessId!] = ["bl/0123456789-live"];
        _requests = new GitHubWork(GitHubWorkStates.Ok);
        Assert.Equal(BacklogStates.Finished, (await Look(s, item)).State);
        await s.CleanupsSettled();
    }

    [Fact]
    public async Task A_repository_without_a_main_branch_can_not_say_that_work_is_on_it()
    {
        using var s = await NewService();
        await Git(Checkout, "branch", "-m", "main", "trunk");
        var item = await Finished(s, commit: true);
        KeptFor(BacklogKeepsOpen.Untold, await Look(s, item));
    }

    /// <summary>Taken back here after it was pushed: the remote still has it.</summary>
    [Fact]
    public async Task What_only_the_remote_still_holds_keeps_it_open()
    {
        using var s = await NewService();
        await Git(_temp.Path, "init", "-q", "--bare", "remote.git");
        await Git(Checkout, "remote", "add", "origin", Path.Combine(_temp.Path, "remote.git"));
        await Git(Checkout, "push", "-q", "origin", "main");
        var item = await Finished(s, commit: true);
        await Git(item.Worktree!.Path, "push", "-q", "origin", item.Worktree.Branch);
        await Git(item.Worktree.Path, "reset", "-q", "--hard", "main");
        _time.Advance(BacklogService.GuessHolds);
        var now = await Look(s, item);
        KeptFor(BacklogKeepsOpen.Work, now);
        Assert.Contains("origin/" + item.Worktree.Branch, now.Close!.Text);
    }

    [Fact]
    public async Task A_word_to_stay_open_said_while_git_is_asked_counts_and_one_said_too_late_is_refused()
    {
        using var s = await NewService();
        var item = await Finished(s);
        // At the last look at the terminal before it is marked: after everything else was read once more.
        var looks = 0;
        _meanwhile = () => looks = 0;
        _onFacts = () => { if (++looks == 2) Assert.Equal(BacklogService.Outcome.Done, s.StayOpen(item.Id, TimeSpan.FromMinutes(3))); };
        KeptFor(BacklogKeepsOpen.Stay, await Look(s, item));
        _meanwhile = _onFacts = null;
        BacklogService.Outcome? late = null;
        _mayEnd = () => { late = s.StayOpen(item.Id, TimeSpan.FromMinutes(3)); return true; };
        await Look(s, item);
        Assert.Equal(BacklogStates.Finished, (await Look(s, item)).State);
        Assert.Equal(BacklogService.Outcome.NotQueued, late);
        await s.CleanupsSettled();
    }

    /// <summary>Too late to keep the terminal, and not too late to count.</summary>
    [Fact]
    public async Task That_it_was_not_solved_counts_even_when_it_is_said_while_it_closes()
    {
        using var s = await NewService();
        var item = await Finished(s);
        _mayEnd = () => { s.SetLanding(item.Id, BacklogLanding.GivenUp); return true; };
        var now = await Look(s, item);
        Assert.True(now is { State: BacklogStates.Finished, Unsolved: true, Succeeded: false });
        await s.CleanupsSettled();
    }

    [Theory]
    [InlineData(true, "pull request #7 is a draft")]
    [InlineData(false, "pull request #7 is open")]
    public async Task An_open_request_keeps_it_open_also_when_its_commits_are_on_main(bool draft, string says)
    {
        using var s = await NewService();
        var item = await Finished(s);
        _requests = new GitHubWork(GitHubWorkStates.Ok, PullRequestsTotal: 1)
        {
            PullRequests = [new GitHubPullRequest(7, "work", "https://example.com/7", null, draft, 0, 0, item.Worktree!.Branch, "", false,
                "yes", null, [], new GitHubChecks("passed", 1, 0, 0, 0, 0, [], []), null, [])],
        };
        var now = await Look(s, item);
        KeptFor(BacklogKeepsOpen.Request, now);
        Assert.EndsWith(says, now.Close!.Text);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(GitHubWorkStates.Error, false)]
    [InlineData(GitHubWorkStates.RateLimited, false)]
    [InlineData(GitHubWorkStates.NotGitHub, true)]
    [InlineData(GitHubWorkStates.NotSignedIn, true)]
    public async Task What_GitHub_may_still_say_is_waited_for(string? state, bool closes)
    {
        using var s = await NewService();
        var item = await Finished(s);
        _requests = state is null ? null : new GitHubWork(state);
        var now = await Look(s, item);
        if (closes) Assert.Equal(BacklogStates.Finished, now.State);
        else KeptFor(BacklogKeepsOpen.Untold, now);
        await s.CleanupsSettled();
    }

    [Fact]
    public async Task A_list_of_requests_that_was_cut_short_does_not_say_that_none_is_open()
    {
        using var s = await NewService();
        var item = await Finished(s);
        _requests = new GitHubWork(GitHubWorkStates.Ok, PullRequestsTotal: 80);
        KeptFor(BacklogKeepsOpen.Untold, await Look(s, item));
    }

    [Fact]
    public async Task A_repository_that_cannot_be_read_keeps_it_open()
    {
        using var s = await NewService();
        var item = await Finished(s);
        // Not its HEAD: a linked worktree has one of its own, and git reads that.
        var (git, away) = (Path.Combine(Checkout, ".git", "objects"), Path.Combine(_temp.Path, "objects"));
        Directory.Move(git, away);
        KeptFor(BacklogKeepsOpen.Untold, await Look(s, item));
        Directory.Move(away, git);
        Assert.Equal(BacklogStates.Finished, (await Look(s, item)).State);
        await s.CleanupsSettled();
    }

    [Fact]
    public async Task Who_turns_up_while_git_is_asked_keeps_it_open()
    {
        using var s = await NewService();
        var item = await Finished(s);
        // A line begun and sent, or erased: nothing is left to see but that somebody was there.
        _meanwhile = () => _facts = _facts! with { Mark = "m2" };
        Assert.Equal(BacklogStates.Running, (await Look(s, item)).State);
        _meanwhile = () => _facts = _facts! with { Unread = 1 };
        KeptFor(BacklogKeepsOpen.Mail, await Look(s, item));
        _facts = _facts! with { Unread = 0 };
        _meanwhile = () => _works = true;
        Assert.Null((await Look(s, item)).Close);
        Assert.Empty(_ended);
    }

    [Fact]
    public async Task A_terminal_that_somebody_turned_to_at_the_last_moment_goes_on()
    {
        using var s = await NewService();
        var item = await Finished(s);
        BacklogCloseStep? onRecord = null;
        _mayEnd = () => { onRecord = s.Store.Get(item.Id)!.Close?.Step; return false; };
        KeptFor(BacklogKeepsOpen.Typing, await Look(s, item));
        // On record before the program is told.
        Assert.Equal(BacklogCloseStep.Closing, onRecord);
    }

    /// <summary>The program is gone at once, and its end is told when its last output was read: looks and ticks come in between.</summary>
    [Fact]
    public async Task A_look_before_the_end_is_told_does_not_forget_that_it_was_closed()
    {
        using var s = await NewService();
        var item = await Finished(s);
        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(item.Id, BacklogLanding.Landed, item.ProcessId));
        var gone = false;
        var (facts, close) = (s.FactsOf!, s.CloseFactsOf!);
        s.FactsOf = pid => gone ? null : facts(pid);
        s.CloseFactsOf = pid => gone ? null : close(pid);
        s.CloseTerminal = (_, _) => Task.FromResult(gone = true);
        Assert.Equal(BacklogCloseStep.Closing, (await Look(s, item)).Close!.Step);
        Assert.Equal(BacklogCloseStep.Closing, (await Look(s, item)).Close!.Step);
        _live.Clear();
        s.OnExited(item.ProcessId!, 129);
        await s.CleanupsSettled();
        Assert.True(s.Store.Get(item.Id) is { Succeeded: true, Close.Step: BacklogCloseStep.Closed });
        Assert.True(Assert.Single(_leases).Done);
    }

    /// <summary>Its end is found by the next daemon, or by a tick: it is the close it was, and its task is not done again.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task An_end_that_nobody_saw_counts_as_the_close_it_was(bool closing, bool done)
    {
        using var s = await NewService();
        var item = await Finished(s);
        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(item.Id, BacklogLanding.Landed, item.ProcessId));
        if (closing) s.Store.Put(s.Store.Get(item.Id)! with { Close = BacklogClose.Next(null, BacklogCloseEvent.Looked, DateTime.UtcNow) });
        _live.Clear();
        await s.TickAsync(CancellationToken.None);
        await s.CleanupsSettled();
        var now = s.Store.Get(item.Id)!;
        Assert.Equal((BacklogStates.Finished, done, closing ? BacklogCloseStep.Closed : null), (now.State, now.Succeeded, now.Close?.Step));
        Assert.Equal(done, Assert.Single(_leases).Done);
    }

    [Fact]
    public async Task A_word_to_stay_open_holds_for_the_rest_that_follows_it_and_no_longer()
    {
        using var s = await NewService();
        _works = true;
        var item = await Finished(s);
        Assert.Equal(BacklogService.Outcome.Done, s.StayOpen(item.Id, TimeSpan.FromHours(2)));
        _works = false;
        await Look(s, item);
        KeptFor(BacklogKeepsOpen.Stay, await Look(s, item));
        // Another turn, which does not ask again.
        _works = true;
        Assert.Null((await Look(s, item)).StayOpen);
        _works = false;
        await Look(s, item);
        Assert.Equal(BacklogStates.Finished, (await Look(s, item)).State);
        await s.CleanupsSettled();
        Assert.Equal(BacklogService.Outcome.NotQueued, s.StayOpen(item.Id, TimeSpan.FromHours(2)));
    }

    [Fact]
    public async Task A_word_to_stay_open_ends_with_its_time()
    {
        using var s = await NewService();
        var item = await Finished(s);
        Assert.Equal(BacklogService.Outcome.Refused, s.StayOpen(item.Id, BacklogStayOpen.Most + TimeSpan.FromMinutes(1)));
        Assert.Equal(BacklogService.Outcome.Done, s.StayOpen(item.Id, TimeSpan.FromMinutes(3)));
        KeptFor(BacklogKeepsOpen.Stay, await Look(s, item));
        Assert.Equal(BacklogStates.Finished, (await Look(s, item)).State);
        await s.CleanupsSettled();
    }

    [Fact]
    public async Task What_was_said_last_stays_when_the_user_ends_the_terminal_and_goes_with_a_new_start()
    {
        using var s = await NewService();
        var item = await Finished(s);
        _facts = _facts! with { Window = true };
        KeptFor(BacklogKeepsOpen.Window, await Look(s, item));
        _live.Clear();
        s.OnExited(item.ProcessId!, 0);
        await s.CleanupsSettled();
        var now = s.Store.Get(item.Id)!;
        Assert.Equal((0, "Merged as #7.", null), (now.ExitCode, now.LastMessage, now.Close));
        Assert.Equal(BacklogService.Outcome.Done, s.Retry(item.Id).Outcome);
        Assert.Null(s.Store.Get(item.Id)!.LastMessage);
    }

    [Fact]
    public async Task What_became_of_it_is_there_after_a_restart()
    {
        var db = Path.Combine(_temp.Path, "backlog.db");
        string id;
        using (var s = await NewService(db))
        {
            var item = await Finished(s);
            id = item.Id;
            Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(item.Id, BacklogLanding.Landed, item.ProcessId));
            Assert.Equal(BacklogStates.Finished, (await Look(s, item)).State);
            await s.CleanupsSettled();
        }
        var now = new BacklogStore(db).Get(id)!;
        Assert.Equal((BacklogCloseStep.Closed, "Merged as #7.", true), (now.Close!.Step, now.LastMessage, now.Succeeded));
    }

    [Fact]
    public void One_that_can_not_be_opened_again_stays_open()
    {
        var item = new BacklogItem { Id = "bl_1", Project = Project, ProjectName = "app", Title = "t", Prompt = "p" };
        Assert.Equal(BacklogKeepsOpen.Conversation, BacklogCloseRule.Decide(item, _facts!, DateTime.UtcNow, _ => "")!.By);
        Assert.Null(BacklogCloseRule.Decide(item with { Conversation = "c-1" }, _facts!, DateTime.UtcNow, _ => ""));
    }

    private const string Session = "0b1f7a52-3c4d-4e5f-8a9b-0c1d2e3f4a5b";

    /// <summary>Closed by itself with its work on main, its worktree and its branch gone.</summary>
    private async Task<BacklogItem> Closed(BacklogService s)
    {
        var item = await Finished(s, commit: true);
        s.Runs(item.ProcessId!, "claude:" + Session);
        await Git(Checkout, "merge", "-q", "--ff-only", item.Worktree!.Branch);
        await Look(s, item);
        await s.CleanupsSettled();
        item = s.Store.Get(item.Id)!;
        Assert.Equal((BacklogCloseStep.Closed, "removed", false), (item.Close!.Step, item.WorktreeState, Directory.Exists(item.Worktree!.Path)));
        return item;
    }

    [Fact]
    public async Task A_closed_one_reopens_in_its_folder_made_again_from_main_and_stays_open_until_the_user_types()
    {
        using var s = await NewService();
        var item = await Closed(s);
        Assert.True(BacklogService.CanReopen(item));
        s.Store.Put(item with { ReleasedFiles = [new("work.txt", _time.GetUtcNow().UtcDateTime)] });
        (BacklogItem Item, string Cwd)? started = null;
        s.Start = (i, _, cwd, _) =>
        {
            Assert.True(Directory.Exists(cwd));
            started = (i, cwd);
            _live.Add(i.ProcessId!);
            return Task.FromResult(BacklogStartResult.Started(i.ProcessId!));
        };

        var (outcome, now, _) = await s.ReopenAsync(item.Id, CancellationToken.None);

        Assert.Equal(BacklogService.Outcome.Done, outcome);
        Assert.Equal((BacklogStates.Running, null, null, "claude:" + Session, "active"), (now!.State, now.Close, now.EndedAt, now.Conversation, now.WorktreeState));
        Assert.Equal((item.RanIn!, true), (started!.Value.Cwd, started.Value.Item.Reopened));
        Assert.NotEqual(item.ProcessId, now.ProcessId);
        // It may change any file of its plan again.
        Assert.Null(now.ReleasedFiles);
        // What was made in its folder before is not its agent's.
        Assert.Equal(_time.GetUtcNow().UtcDateTime, now.ReopenedAt);
        // What it brought to main is there.
        Assert.True(File.Exists(Path.Combine(item.RanIn!, "work.txt")));
        Assert.Equal(BacklogService.Outcome.Refused, (await s.ReopenAsync(item.Id, CancellationToken.None)).Outcome);

        // Its agent rests at its prompt without a turn since: it holds no place, and only the word given for it keeps it open.
        var facts = s.FactsOf;
        DateTime? typed = null;
        var turns = false;
        s.FactsOf = pid => facts(pid) is { } f ? (turns ? f : f with { TurnEnded = false, WakeUps = null, Asked = null }) with { UserPromptAt = typed } : null;
        await s.TickAsync(CancellationToken.None);
        _time.Advance(BacklogService.IdleGrace);
        await s.TickAsync(CancellationToken.None);
        Assert.True(s.SlotOf(s.Store.Get(item.Id)!)!.Free);
        KeptFor(BacklogKeepsOpen.Stay, await Look(s, now));
        // A turn for a message that waited is not the user's.
        turns = _works = true;
        await Look(s, now);
        _works = false;
        await Look(s, now);
        _time.Advance(BacklogService.IdleGrace);
        KeptFor(BacklogKeepsOpen.Stay, await Look(s, now));
        _works = true;
        typed = _time.GetUtcNow().UtcDateTime;
        await Look(s, now);
        _works = false;
        await Look(s, now);
        var over = await Look(s, now);
        await s.CleanupsSettled();
        Assert.Equal((BacklogStates.Finished, BacklogCloseStep.Closed), (over.State, over.Close!.Step));
        Assert.False(Directory.Exists(item.RanIn));
        // The run was measured the first time.
        Assert.Single(s.Store.Runs());
    }

    [Fact]
    public async Task One_reopened_and_left_alone_closes_after_its_day()
    {
        using var s = await NewService();
        var item = await Closed(s);
        var facts = s.FactsOf;
        s.FactsOf = pid => facts(pid) is { } f ? f with { TurnEnded = false, WakeUps = null, Asked = null } : null;
        s.Start = (i, _, _, _) => { _live.Add(i.ProcessId!); return Task.FromResult(BacklogStartResult.Started(i.ProcessId!)); };
        var now = (await s.ReopenAsync(item.Id, CancellationToken.None)).Item!;
        await s.TickAsync(CancellationToken.None);
        _time.Advance(BacklogStayOpen.Most);
        Assert.Equal(BacklogCloseStep.Closed, (await Look(s, now)).Close!.Step);
    }

    [Fact]
    public async Task Nobody_takes_it_out_or_starts_it_anew_while_it_is_reopened()
    {
        using var s = await NewService();
        var item = await Closed(s);
        var tried = new List<BacklogService.Outcome>();
        s.Worktrees = new Meddled(s.Worktrees!, () => tried.AddRange([s.Remove(item.Id), s.Retry(item.Id).Outcome]));
        s.Start = (i, _, _, _) =>
        {
            tried.Add(s.Remove(item.Id));
            Assert.Equal(0, s.ClearEnded(null).Removed);
            _live.Add(i.ProcessId!);
            return Task.FromResult(BacklogStartResult.Started(i.ProcessId!));
        };
        Assert.Equal(BacklogService.Outcome.Done, (await s.ReopenAsync(item.Id, CancellationToken.None)).Outcome);
        Assert.Equal([BacklogService.Outcome.Busy, BacklogService.Outcome.Busy, BacklogService.Outcome.Busy], tried);
    }

    /// <summary>What git prints names folders of this host, and is for the log.</summary>
    [Fact]
    public async Task What_git_says_of_a_folder_it_can_not_make_again_is_not_told()
    {
        using var s = await NewService();
        var item = await Closed(s);
        await File.WriteAllTextAsync(item.RanIn!, "in the way");
        var (outcome, _, why) = await s.ReopenAsync(item.Id, CancellationToken.None);
        Assert.Equal((BacklogService.Outcome.Refused, "Its worktree could not be made again: git refused to add it"), (outcome, why));
    }

    [Fact]
    public async Task Only_the_user_reopens_one_over_the_pause_or_the_limit()
    {
        using var s = await NewService();
        var item = await Closed(s);
        s.SetPaused(null, true);
        Assert.Equal(BacklogService.Outcome.Refused, (await s.ReopenAsync(item.Id, CancellationToken.None, byUser: false)).Outcome);
        Assert.Equal(BacklogService.Outcome.Done, (await s.ReopenAsync(item.Id, CancellationToken.None)).Outcome);
    }

    private sealed class Meddled(IBacklogWorktrees real, Action meanwhile) : IBacklogWorktrees
    {
        public Task<BacklogWorktree?> CreateAsync(string checkout, string itemId, CancellationToken ct, Func<BacklogWorktree, bool>? record = null, string? at = null) =>
            real.CreateAsync(checkout, itemId, ct, record, at);

        public Task<BacklogWorktree> RemakeAsync(BacklogWorktree removed, string itemId, CancellationToken ct, Func<BacklogWorktree, bool> record)
        {
            meanwhile();
            return real.RemakeAsync(removed, itemId, ct, record);
        }

        public Task<string> CleanupAsync(BacklogWorktree worktree, CancellationToken ct) => real.CleanupAsync(worktree, ct);
    }

    [Fact]
    public async Task A_folder_that_is_still_there_is_gone_on_with_as_it_is()
    {
        using var s = await NewService();
        var item = await Finished(s, commit: true);
        s.Runs(item.ProcessId!, "claude:" + Session);
        _live.Remove(item.ProcessId!);
        s.OnExited(item.ProcessId!, 0);
        await s.CleanupsSettled();
        var tip = await Git(item.Worktree!.Path, "rev-parse", "HEAD");

        var (outcome, now, _) = await s.ReopenAsync(item.Id, CancellationToken.None);

        Assert.Equal((BacklogService.Outcome.Done, item.Worktree), (outcome, now!.Worktree));
        Assert.Equal(tip, await Git(item.Worktree.Path, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task One_that_could_not_be_reopened_is_as_it_was_and_says_why()
    {
        using var s = await NewService();
        var item = await Closed(s);
        s.Start = (_, _, _, _) => Task.FromResult(BacklogStartResult.Failed("agent-not-found: claude is not installed on this host", final: true));

        var (outcome, _, why) = await s.ReopenAsync(item.Id, CancellationToken.None);
        await s.CleanupsSettled();

        Assert.Equal((BacklogService.Outcome.Refused, "It could not be reopened: claude is not installed on this host"), (outcome, why));
        var now = s.Store.Get(item.Id)!;
        Assert.Equal((item.State, item.Close, item.EndedAt, item.ProcessId, "removed"), (now.State, now.Close, now.EndedAt, now.ProcessId, now.WorktreeState));
        Assert.False(Directory.Exists(item.RanIn));
        Assert.True(BacklogService.CanReopen(now));
    }

    [Theory]
    [InlineData(BacklogAgents.Claude, null)]
    [InlineData(BacklogAgents.Claude, "claude:not-an-id")]
    [InlineData(BacklogAgents.Agy, "claude:" + Session)]
    public async Task Without_a_conversation_its_agent_can_go_on_with_it_does_not_reopen(string agent, string? conversation)
    {
        using var s = await NewService();
        var item = await Closed(s) with { Agent = agent, Conversation = conversation };
        s.Store.Put(item);
        Assert.False(BacklogService.CanReopen(item));
        Assert.Equal(BacklogService.Outcome.Refused, (await s.ReopenAsync(item.Id, CancellationToken.None)).Outcome);
        Assert.Equal(item, s.Store.Get(item.Id));
    }

    /// <summary>
    /// An agent whose card was answered, and which then told the user to type a command at its own prompt (the slop-mcp release, 29 Dec 2026). Its
    /// words are not read: it reports needs-input, and that stands over its Stop, a ping the daemon types, and until the user's own prompt.
    /// </summary>
    [Fact]
    public async Task One_that_said_it_needs_the_user_at_its_prompt_stays_open_until_they_have_typed_there()
    {
        using var s = await NewService();
        using var agent = new AgentTerminal(_time);
        var item = await Finished(s, commit: true);
        var processes = agent.Processes;
        s.FactsOf = _ => processes.BacklogFactsOf(agent.Id);
        s.CloseFactsOf = pid => _live.Contains(pid) ? processes.CloseFactsOf(agent.Id) : null;
        var end = s.CloseTerminal!;
        s.CloseTerminal = (pid, mark) => processes.CloseFactsOf(agent.Id)?.Mark == mark ? end(pid, mark) : Task.FromResult(false);

        await agent.HookAsync("UserPromptSubmit", ActivityClassifier.Working);
        await agent.ReportAsync(new { processId = agent.Id, callerToken = agent.Token, state = "needs-input", evidence = "Type /plugin update slop-mcp here" });
        await agent.HookAsync("PostToolUse", ActivityClassifier.Working);
        await agent.HookAsync("Stop", ActivityClassifier.Idle);
        await Git(Checkout, "merge", "-q", "--ff-only", item.Worktree!.Branch);
        await Look(s, item);
        var now = await Look(s, item);
        KeptFor(BacklogKeepsOpen.NeedsInput, now);
        Assert.Contains("Type /plugin update slop-mcp here", now.Close!.Text);

        // The daemon types a ping, and the agent answers that.
        agent.Type("You have mail\r", fromUser: false);
        await agent.HookAsync("UserPromptSubmit", ActivityClassifier.Working);
        await agent.HookAsync("Stop", ActivityClassifier.Idle);
        await Look(s, item);
        KeptFor(BacklogKeepsOpen.NeedsInput, await Look(s, item));

        agent.Type("/plugin update slop-mcp\r", fromUser: true);
        await agent.HookAsync("UserPromptSubmit", ActivityClassifier.Working);
        await agent.HookAsync("Stop", ActivityClassifier.Idle);
        await Look(s, item);
        Assert.Equal(BacklogStates.Finished, (await Look(s, item)).State);
        await s.CleanupsSettled();
    }

    /// <summary>
    /// A release whose pull request was merged, and whose next step, pushing the tag, was refused by Claude's own permission check (2 Jan 2027). Its
    /// session was closed and its task told as done, while the user was to type a line there.
    /// </summary>
    [Theory]
    [InlineData("typed")]
    [InlineData("done")]
    [InlineData("exit")]
    public async Task Merged_work_does_not_speak_for_one_whose_step_was_refused(string then)
    {
        using var s = await NewService();
        using var agent = new AgentTerminal(_time);
        var (item, reminders) = await Refused(s, agent);

        var now = await Look(s, item);
        KeptFor(BacklogKeepsOpen.Word, now);
        Assert.Contains("a step of its was refused", now.Close!.Text);
        if (then == "exit")
        {
            _live.Remove(item.ProcessId!);
            s.OnExited(item.ProcessId!, 0);
            now = s.Store.Get(item.Id)!;
            Assert.Equal((false, true), (now.Succeeded, now.IsUnclosed));
            Assert.Contains("a step of its was refused", s.UnclosedText(now));
            await s.CleanupsSettled();
            Assert.Empty(_leases);
            return;
        }

        for (var i = 0; i < 20; i++) now = await Look(s, item);
        KeptFor(BacklogKeepsOpen.Word, now);
        Assert.Contains("a step of its was refused", now.Close!.Text);
        Assert.Contains("a step of its was refused", s.UnclosedText(now));
        Assert.Equal(2, reminders.Count);

        // A line the daemon types begins a turn too, and settles nothing.
        agent.Type("The user answered your card\r", fromUser: false);
        await agent.HookAsync("UserPromptSubmit", ActivityClassifier.Working);
        await agent.HookAsync("Stop", ActivityClassifier.Idle);
        await Look(s, item);
        KeptFor(BacklogKeepsOpen.Word, await Look(s, item));
        Assert.Empty(_leases);

        if (then == "done") Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(item.Id, BacklogLanding.Landed));
        else
        {
            agent.Type("git push origin v1\r", fromUser: true);
            await agent.HookAsync("UserPromptSubmit", ActivityClassifier.Working);
            await agent.HookAsync("Stop", ActivityClassifier.Idle);
            await Look(s, item);
        }
        now = await Look(s, item);
        await s.CleanupsSettled();
        Assert.Equal((BacklogStates.Finished, true), (now.State, now.Succeeded));
        Assert.True(Assert.Single(_leases).Done);
    }

    [Fact]
    public async Task A_refused_step_is_still_known_to_the_server_that_takes_over()
    {
        var db = Path.Combine(_temp.Path, "backlog.db");
        BacklogItem item;
        using (var s = await NewService(db))
        using (var agent = new AgentTerminal(_time))
        {
            (item, _) = await Refused(s, agent);
            KeptFor(BacklogKeepsOpen.Word, await Look(s, item));
        }
        // Its terminal says nothing of it any more.
        using var next = await NewService(db);
        next.AskAgent = (_, _, _) => Task.FromResult(true);
        await Look(next, item);
        KeptFor(BacklogKeepsOpen.Word, await Look(next, item));
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("a subagent's step")]
    [InlineData("before the user's prompt")]
    [InlineData("after its word")]
    public async Task Merged_work_still_closes_one_with_no_refused_step_of_its_own_left(string refused)
    {
        using var s = await NewService();
        using var agent = new AgentTerminal(_time);
        var (item, reminders) = await Refused(s, agent, refused);
        var now = await Look(s, item);
        await s.CleanupsSettled();
        Assert.Equal((BacklogStates.Finished, true), (now.State, now.Succeeded));
        Assert.Empty(reminders);
    }

    /// <summary>An item whose work is on main, and whose agent ended its turn after a step of its was refused, without a word.</summary>
    private async Task<(BacklogItem Item, List<string> Reminders)> Refused(BacklogService s, AgentTerminal agent, string how = "its last step")
    {
        var reminders = new List<string>();
        s.AskAgent = (_, text, _) => { reminders.Add(text); return Task.FromResult(true); };
        var processes = agent.Processes;
        s.FactsOf = pid => _live.Contains(pid) ? processes.BacklogFactsOf(agent.Id) : null;
        s.CloseFactsOf = pid => _live.Contains(pid) ? processes.CloseFactsOf(agent.Id) : null;
        await agent.HookAsync("UserPromptSubmit", ActivityClassifier.Working);
        var item = await Finished(s, commit: true);
        await s.CloseFinishedAsync(CancellationToken.None);
        item = s.Store.Get(item.Id)! with { Worked = true };
        s.Store.Put(item);
        await Git(Checkout, "merge", "-q", "--ff-only", item.Worktree!.Branch);
        if (how == "a subagent's step") await agent.HookAsync("SubagentStart", ActivityClassifier.Working, "a-1");
        if (how == "after its word") Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(item.Id, BacklogLanding.Landed, item.ProcessId));
        if (how != "nothing")
        {
            await agent.HookAsync("PreToolUse", ActivityClassifier.Working);
            await agent.HookAsync("PermissionDenied", ActivityClassifier.Working, how == "a subagent's step" ? "a-1" : null);
        }
        if (how == "a subagent's step") await agent.HookAsync("SubagentStop", ActivityClassifier.Working, "a-1");
        if (how == "before the user's prompt")
        {
            agent.Type("leave it\r", fromUser: true);
            await agent.HookAsync("UserPromptSubmit", ActivityClassifier.Working);
        }
        await agent.HookAsync("Stop", ActivityClassifier.Idle);
        await s.TickAsync(CancellationToken.None);
        return (s.Store.Get(item.Id)!, reminders);
    }

    /// <summary>A claude terminal in the daemon's own handler, whose hooks report as bctl sends them.</summary>
    private sealed class AgentTerminal : IDisposable
    {
        private readonly FakeTimeProvider _time;
        private readonly ServerClient _client = WireCapture.NewClient().Client;
        private readonly ManagedProcess _term;

        public string Id { get; } = "close-" + Guid.NewGuid().ToString("N");
        public string Token { get; }
        public ProcessRpcHandler Processes { get; }

        public AgentTerminal(FakeTimeProvider time)
        {
            _time = time;
            var clients = new ConcurrentDictionary<string, ServerClient> { [_client.Id] = _client };
            Processes = new ProcessRpcHandler(new(), clients) { ActivityClock = time, HostCpuOverride = _ => TimeSpan.Zero };
            _term = new ManagedProcess(new ProcessModel
            {
                Id = Id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "claude", Name = "claude", StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
            }, new QuietPty(), onExited: null, hasScreen: true) { ProcessTable = () => [], StatusClock = time };
            Processes.SeedProcessForTest(_term);
            Token = ProcessTokens.Issue(Id);
        }

        public async Task ReportAsync(object args)
        {
            _time.Advance(TimeSpan.FromMilliseconds(10));
            var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, "process.reportActivity", args))!;
            await Processes.HandleAsync("process.reportActivity", _client, request, CancellationToken.None);
        }

        public Task HookAsync(string hook, string state, string? agentId = null) => ReportAsync(new
        {
            processId = Id, callerToken = Token, hook = ClaudeHookScope.Agent, @event = hook, state, agentId, lifecycle = "hook:" + hook,
            at = _time.GetUtcNow().AddMilliseconds(10).ToUnixTimeMilliseconds(),
            background = hook == "Stop" ? new { tasks = Array.Empty<object>(), wakeups = 0, said = "Released." } : null,
        });

        public void Type(string keys, bool fromUser) => _term.WriteInput(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(keys)), fromUser);

        public void Dispose()
        {
            ProcessTokens.Revoke(Id);
            _term.Dispose();
        }
    }
}
