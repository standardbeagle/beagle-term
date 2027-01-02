using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>The repositories behind Ready to run, over the host's git: a remote, a checkout of it, and the worktrees items work in.</summary>
public sealed class BacklogMainTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("backlog-main");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero));
    private readonly BacklogMain _main;
    private string Remote => Path.Combine(_temp.Path, "remote.git");
    private string Checkout => Path.Combine(_temp.Path, "app");
    private string Other => Path.Combine(_temp.Path, "other");

    public BacklogMainTests() => _main = new BacklogMain(_time);
    public void Dispose() => _temp.Dispose();

    private static async Task<string> Git(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunCappedAsync("git",
            ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args], CancellationToken.None,
            new ProcessRunner.Options { Timeout = TimeSpan.FromSeconds(60), NullStandardInput = true });
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout.Trim();
    }

    private static async Task<string> Save(string dir, string file, string text)
    {
        var path = Path.Combine(dir, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, text);
        await Git(dir, "add", "--all");
        await Git(dir, "commit", "-q", "-m", file);
        return await Git(dir, "rev-parse", "HEAD");
    }

    /// <summary>The remote, the user's checkout, and somebody else's, who pushes to it. Returns main's first commit.</summary>
    private async Task<string> NewRepos()
    {
        await Git(_temp.Path, "init", "-q", "--bare", "-b", "main", Remote);
        await Git(_temp.Path, "clone", "-q", Remote, Other);
        await Git(Other, "checkout", "-q", "-B", "main");
        var first = await Save(Other, "src/one/a.cs", "1");
        await Git(Other, "push", "-q", "origin", "main");
        await Git(_temp.Path, "clone", "-q", Remote, Checkout);
        return first;
    }

    [Fact]
    public async Task Main_is_the_remotes_and_is_fetched_at_most_once_a_minute()
    {
        var first = await NewRepos();
        Assert.Equal(first, (await _main.ReadAsync(Checkout, null, CancellationToken.None)).Head);
        var second = await Save(Other, "src/two/b c.cs", "2");
        await Git(Other, "push", "-q", "origin", "main");

        Assert.Equal(first, (await _main.ReadAsync(Checkout, first, CancellationToken.None)).Head);
        _time.Advance(BacklogMain.FetchEvery);
        var now = await _main.ReadAsync(Checkout, first, CancellationToken.None);
        Assert.Equal(second, now.Head);
        Assert.Equal(["src/two/b c.cs"], now.Changed);
        // The checkout itself is the user's.
        Assert.Equal(first, await Git(Checkout, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task What_cannot_be_told_is_never_nothing_changed()
    {
        await NewRepos();
        Assert.Equal(BacklogMain.Everything, (await _main.ReadAsync(Checkout, new string('d', 40), CancellationToken.None)).Changed);

        Directory.Move(Remote, Remote + ".away");
        _time.Advance(BacklogMain.FetchEvery);
        var gone = await _main.ReadAsync(Checkout, null, CancellationToken.None);
        Assert.Null(gone.Head);
        Assert.NotNull(gone.Error);
        // Asked again within the minute it is still not known.
        Assert.Null((await _main.ReadAsync(Checkout, null, CancellationToken.None)).Head);

        // A folder that lost its git, or never had one.
        Assert.Equal(BacklogMain.Everything, (await _main.ReadAsync(_temp.Path, new string('d', 40), CancellationToken.None)).Changed);
        Assert.Equal(BacklogMain.NoGit, (await _main.ReadAsync(_temp.Path, null, CancellationToken.None)).Head);
    }

    [Fact]
    public async Task Recent_commits_are_those_of_mains_own_line_with_all_a_merge_brought()
    {
        await NewRepos();
        await Git(Other, "checkout", "-q", "-b", "topic");
        await Save(Other, "docs/a b.md", "1");
        await Save(Other, "docs/ü.md", "1");
        await Git(Other, "checkout", "-q", "main");
        await Git(Other, "merge", "-q", "--no-ff", "-m", "merge", "topic");
        await Git(Other, "push", "-q", "origin", "main");
        await Git(Checkout, "fetch", "-q");

        // Git dates the commits by the real clock.
        var commits = await new BacklogMain().RecentCommitsAsync(Checkout, TimeSpan.FromDays(1), CancellationToken.None);
        Assert.Equal(["docs/a b.md|docs/ü.md", "src/one/a.cs"], commits!.Select(c => string.Join('|', c)));
        var later = new BacklogMain(new FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(3)));
        Assert.Empty((await later.RecentCommitsAsync(Checkout, TimeSpan.FromDays(1), CancellationToken.None))!);
        Assert.Null(await _main.RecentCommitsAsync(_temp.Path, TimeSpan.FromDays(1), CancellationToken.None));
    }

    /// <summary>As <see cref="NewRepos"/>, but main holds only docs, and the code is on develop. Returns develop's commit.</summary>
    private async Task<string> CodeOnAnotherBranch()
    {
        await Git(_temp.Path, "init", "-q", "--bare", "-b", "main", Remote);
        await Git(_temp.Path, "clone", "-q", Remote, Other);
        await Git(Other, "checkout", "-q", "-B", "main");
        await Save(Other, "docs/plan.md", "1");
        await Git(Other, "push", "-q", "origin", "main");
        await Git(Other, "checkout", "-q", "-b", "develop");
        var code = await Save(Other, "src/one/a.cs", "1");
        await Git(Other, "push", "-q", "origin", "develop");
        await Git(_temp.Path, "clone", "-q", Remote, Checkout);
        return code;
    }

    private sealed class Writer(DateTime now, bool finds = true) : IPlanWriter
    {
        public readonly List<string> Commits = [];
        public Task<PlanAnswer> WriteAsync(PlanRequest request, string folder, string commit, CancellationToken ct)
        {
            Commits.Add(commit);
            return Task.FromResult(finds && File.Exists(Path.Combine(folder, "src/one/a.cs"))
                ? new PlanAnswer(new WorkPlan { Revision = 0, Summary = "x", Touches = ["src/one/a.cs"], CheckedCommit = commit, CheckedAt = now, WrittenBy = "agent", WrittenAt = now })
                : new PlanAnswer(null, PlanNamedFiles.Problem(["src/one/a.cs"])));
        }
        public Task<OverviewAnswer> LookOverAsync(OverviewRequest request, string folder, CancellationToken ct) =>
            Task.FromResult(new OverviewAnswer(BacklogOverview.Read("""{"items":[]}""", request)));
    }

    private BacklogService OnBranches(Dictionary<string, string> folders, IPlanWriter? writer = null, bool plansFirst = true, Action<BacklogItem>? started = null) =>
        new(new BacklogStore(null), _time, 5, plansFirst: plansFirst)
        {
            NudgeOnChange = false, InstanceId = "daemon-1", IsLive = _ => true, Main = _main, ProjectRoot = _ => Checkout, Home = _temp.Path,
            Worktrees = new GitBacklogWorktrees(), PlanFolders = new GitBacklogWorktrees(), PlanWriter = writer,
            Start = (item, _, cwd, _) =>
            {
                folders[item.Id] = cwd;
                started?.Invoke(item);
                return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
            },
        };

    private static string AddTo(BacklogService s, string? baseBranch) =>
        s.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, "do it", null, null, BacklogPriority.Normal, null, null, null, BaseBranch: baseBranch)).Item!.Id;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_item_whose_code_is_not_on_the_default_branch_is_planned_started_and_landed_there(bool saidOfTheProject)
    {
        var code = await CodeOnAnotherBranch();
        var folders = new Dictionary<string, string>();
        var writer = new Writer(_time.GetUtcNow().UtcDateTime);
        var told = "";
        var s = OnBranches(folders, writer, started: i => told = i.Prompt);
        if (saidOfTheProject) Assert.Equal(BacklogService.Outcome.Done, s.SetPlanSettings(null, "app", baseBranch: "develop"));
        var id = AddTo(s, saidOfTheProject ? null : "develop");

        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        var planned = s.Store.Get(id)!;
        Assert.Equal((BacklogStates.Ready, code, "develop"), (planned.State, planned.Plan?.CheckedCommit, planned.Plan?.BaseBranch));
        Assert.Equal([code], writer.Commits);

        await s.TickAsync(CancellationToken.None);
        var running = s.Store.Get(id)!;
        Assert.Equal((BacklogStates.Running, "develop"), (running.State, running.Worktree?.BaseBranch));
        Assert.NotEqual(Checkout, folders[id]);
        Assert.Equal(code, await Git(folders[id], "rev-parse", "HEAD"));
        Assert.Contains("develop", told);

        await Save(folders[id], "src/one/a.cs", "better");
        await Git(folders[id], "push", "-q", "origin", "HEAD:topic");
        s.OnExited("p-" + id, 0);
        Assert.True(await s.SettledAsync(TestTimeouts.Hang));
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal((BacklogLanding.Waiting, "kept: 1 commit not on develop"), (s.Store.Get(id)!.Landing, s.Store.Get(id)!.WorktreeState));

        // What the project says now is of the next work: this one ends where it began.
        if (saidOfTheProject) s.SetPlanSettings(null, "app", baseBranch: "");
        await Git(Other, "fetch", "-q");
        await Git(Other, "merge", "-q", "origin/topic");
        await Git(Other, "push", "-q", "origin", "develop");
        _time.Advance(BacklogMain.FetchEvery);
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(BacklogLanding.Landed, s.Store.Get(id)!.Landing);
    }

    [Fact]
    public async Task Without_plans_an_item_starts_from_its_branch_too()
    {
        var code = await CodeOnAnotherBranch();
        var folders = new Dictionary<string, string>();
        var s = OnBranches(folders, plansFirst: false);
        var id = AddTo(s, "develop");
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(code, await Git(folders[id], "rev-parse", "HEAD"));
        Assert.NotEqual(Checkout, folders[id]);
        Assert.Equal("develop", s.Store.Get(id)!.Worktree!.BaseBranch);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_branch_that_is_not_there_is_named_and_the_default_never_takes_its_place(bool plansFirst)
    {
        await CodeOnAnotherBranch();
        var (folders, writer) = (new Dictionary<string, string>(), new Writer(_time.GetUtcNow().UtcDateTime));
        var s = OnBranches(folders, writer, plansFirst);
        var id = AddTo(s, "nowhere");
        if (plansFirst) await s.PlanNextAsync(CancellationToken.None);
        await s.TickAsync(CancellationToken.None);
        var item = s.Store.Get(id)!;
        Assert.Contains("no branch nowhere", plansFirst ? item.PlanProblem : item.Reason);
        Assert.Empty(folders);
        Assert.Empty(writer.Commits);
        Assert.Null((await _main.ReadAsync(Checkout, null, CancellationToken.None, "nowhere")).Head);
        Assert.Contains("no branch develop", (await _main.ReadAsync(_temp.Path, null, CancellationToken.None, "develop")).Error);
    }

    [Theory]
    [InlineData(null, "main")]
    [InlineData("develop", "develop")]
    public async Task A_plan_that_fails_says_which_branch_and_commit_was_looked_at(string? baseBranch, string named)
    {
        await CodeOnAnotherBranch();
        var writer = new Writer(_time.GetUtcNow().UtcDateTime, finds: false);
        var s = OnBranches([], writer);
        var id = AddTo(s, baseBranch);
        await s.PlanNextAsync(CancellationToken.None);
        var problem = s.Store.Get(id)!.PlanProblem;
        Assert.Contains("src/one/a.cs", problem);
        Assert.EndsWith($"Looked at the branch {named}, commit {Assert.Single(writer.Commits)[..8]}", problem);
    }

    [Fact]
    public async Task Another_branch_for_the_project_makes_its_plans_out_of_date()
    {
        await CodeOnAnotherBranch();
        var writer = new Writer(_time.GetUtcNow().UtcDateTime);
        var s = OnBranches([], writer);
        s.SetPlanSettings(null, "app", baseBranch: "develop");
        var (follows, own) = (AddTo(s, null), AddTo(s, "develop"));
        await s.PlanNextAsync(CancellationToken.None);
        await s.PlanNextAsync(CancellationToken.None);
        Assert.Empty(s.Store.Get(follows)!.Plan!.ChangedSince);

        s.SetPlanSettings(null, "app", baseBranch: "");
        await s.WatchAsync(CancellationToken.None);
        Assert.NotEmpty(s.Store.Get(follows)!.Plan!.ChangedSince);
        Assert.Empty(s.Store.Get(own)!.Plan!.ChangedSince);
        Assert.Equal(["develop"], s.BaseBranchesIn("app").All);
    }

    [Fact]
    public async Task Work_begun_in_the_checkout_keeps_to_the_default_when_the_project_gets_a_branch()
    {
        await CodeOnAnotherBranch();
        var folders = new Dictionary<string, string>();
        var s = OnBranches(folders, plansFirst: false);
        var id = AddTo(s, null);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(Checkout, folders[id]);
        s.SetPlanSettings(null, "app", baseBranch: "develop");
        Assert.Null(s.BaseBranchOf(s.Store.Get(id)!));
    }

    [Fact]
    public async Task A_branch_of_an_item_is_merged_only_on_the_one_its_work_ends_on()
    {
        await CodeOnAnotherBranch();
        var folders = new Dictionary<string, string>();
        var s = OnBranches(folders, plansFirst: false);
        var id = AddTo(s, "develop");
        await s.TickAsync(CancellationToken.None);
        var branch = s.Store.Get(id)!.Worktree!.Branch;
        // Another item starts from that very branch, and one from a third.
        AddTo(s, branch);
        AddTo(s, "release/2");
        var bases = s.BaseBranchesIn("app");
        Assert.Equal(["develop"], bases.For(branch));
        Assert.Null(bases.For("somebodys"));

        await Save(folders[id], "src/one/b.cs", "2");
        await Git(folders[id], "push", "-q", "origin", "HEAD:release/2", "HEAD:main", "HEAD:refs/heads/" + branch);
        var ledger = new BranchLedger(_main, new BranchDrops(Path.Combine(_temp.Path, "drops"), _time), _time)
        {
            FoldersOf = _ => [Checkout], WorkersOf = (_, _) => new([], false, null), BasesOf = s.BaseBranchesIn,
        };
        var (left, problem) = await ledger.LeftAsync("app", Checkout, b => b == branch, CancellationToken.None);
        Assert.Null(problem);
        Assert.Equal((branch, 1), (Assert.Single(left).Name, left[0].Commits));

        // Whoever brings it to its end is told where that is.
        var (_, settler) = s.SettleBranch("app", "app", new BranchWork(left[0], null, false, null, BranchStanding.Leftover), byUser: true);
        Assert.Equal("develop", settler!.BaseBranch);

        await Git(folders[id], "push", "-q", "origin", "HEAD:develop");
        _time.Advance(BacklogMain.FetchEvery);
        Assert.Empty((await ledger.LeftAsync("app", Checkout, b => b == branch, CancellationToken.None)).Left);
    }

    [Fact]
    public async Task A_settler_goes_by_the_default_when_the_work_began_there_or_its_branch_is_gone()
    {
        await CodeOnAnotherBranch();
        var folders = new Dictionary<string, string>();
        var s = OnBranches(folders, plansFirst: false);
        BranchWork Left(string branch, string tip) => new(new BranchFacts(branch, tip, true, null, null, 1, 0, _time.GetUtcNow().UtcDateTime, "x"), null, false, null, BranchStanding.Leftover);
        var id = AddTo(s, null);
        await s.TickAsync(CancellationToken.None);
        s.SetPlanSettings(null, "app", baseBranch: "develop");
        var (_, settler) = s.SettleBranch("app", "app", Left("bl/" + id[3..], "t1"), byUser: true);
        Assert.Null(s.BaseBranchOf(settler!));
        // Nobody knows whose it is: as the project says.
        var (_, other) = s.SettleBranch("app", "app", Left("somebodys", "t2"), byUser: true);
        Assert.Equal("develop", s.BaseBranchOf(other!));

        await Git(Remote, "branch", "-D", "develop");
        _time.Advance(BacklogMain.FetchEvery);
        for (var i = 0; i < 4 && !folders.ContainsKey(other!.Id); i++) await s.TickAsync(CancellationToken.None);
        Assert.Contains(other!.Id, folders);
        Assert.Null(s.BaseBranchOf(s.Store.Get(other.Id)!));
    }

    [Fact]
    public async Task A_worktree_is_not_made_again_from_a_branch_that_is_gone()
    {
        await CodeOnAnotherBranch();
        var folders = new Dictionary<string, string>();
        var s = OnBranches(folders, plansFirst: false);
        var id = AddTo(s, "develop");
        await s.TickAsync(CancellationToken.None);
        s.OnExited("p-" + id, 0);
        Assert.True(await s.SettledAsync(TestTimeouts.Hang));
        Assert.False(Directory.Exists(folders[id]));
        await Git(Remote, "branch", "-D", "develop");
        _time.Advance(BacklogMain.FetchEvery);
        s.Store.Put(s.Store.Get(id)! with { Conversation = "claude:0b1f7a52-3c4d-4e5f-8a9b-0c1d2e3f4a5b" });
        var (outcome, _, why) = await s.ReopenAsync(id, CancellationToken.None);
        Assert.Equal(BacklogService.Outcome.Refused, outcome);
        Assert.Contains("no branch develop", why);
    }

    [Fact]
    public async Task A_plan_for_another_branch_never_decides_where_the_work_starts()
    {
        var code = await CodeOnAnotherBranch();
        var folders = new Dictionary<string, string>();
        // Plans are written only when asked for, so nobody looks at this one again: it starts all the same, from the branch it has now.
        var s = OnBranches(folders, new Writer(_time.GetUtcNow().UtcDateTime));
        s.SetPlanSettings(false);
        var id = AddTo(s, null);
        var docs = (await _main.ReadAsync(Checkout, null, CancellationToken.None)).Head!;
        var now = _time.GetUtcNow().UtcDateTime;
        Assert.Null(s.SetPlan(id, new WorkPlan { Revision = 0, Summary = "x", Touches = ["src/one"], CheckedCommit = docs, CheckedAt = now, WrittenBy = "agent", WrittenAt = now }, 0).Problem);
        s.SetPlanSettings(null, "app", baseBranch: "develop");
        await s.WatchAsync(CancellationToken.None);
        for (var n = 0; n < 3 && folders.Count == 0; n++) await s.TickAsync(CancellationToken.None);
        Assert.Equal(code, await Git(folders[id], "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task Without_a_remote_the_local_main_counts()
    {
        var repo = Path.Combine(_temp.Path, "alone");
        await Git(_temp.Path, "init", "-q", "-b", "main", repo);
        var first = await Save(repo, "a", "1");
        await Git(repo, "checkout", "-q", "-b", "topic");
        await Save(repo, "b", "2");
        Assert.Equal(first, (await _main.ReadAsync(repo, null, CancellationToken.None)).Head);
    }

    [Fact]
    public async Task An_agents_work_is_what_it_changed_itself_and_not_what_it_took_over_from_main()
    {
        var first = await NewRepos();
        var wt = (await new GitBacklogWorktrees().CreateAsync(Checkout, "bl_one", CancellationToken.None, at: first))!;
        await Save(wt.Path, "src/three/c.cs", "3");
        await Save(Other, "src/two/b.cs", "2");
        await Git(Other, "push", "-q", "origin", "main");
        await _main.ReadAsync(Checkout, null, CancellationToken.None);
        await Git(wt.Path, "merge", "-q", "--no-edit", "origin/main");
        await File.WriteAllTextAsync(Path.Combine(wt.Path, "new.txt"), "x");

        var work = (await _main.WorkAsync(wt.Path, CancellationToken.None))!;
        Assert.Equal(["new.txt", "src/three/c.cs"], work.Paths);
        Assert.True(work.Uncommitted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Work_has_landed_when_main_has_it_merged_or_squashed_even_if_main_went_on(bool squash)
    {
        var first = await NewRepos();
        var wt = (await new GitBacklogWorktrees().CreateAsync(Checkout, "bl_one", CancellationToken.None, at: first))!;
        await Save(wt.Path, "src/three/c.cs", "3");
        var tip = await Save(wt.Path, "src/three/d.cs", "4");
        await Git(wt.Path, "push", "-q", "origin", "HEAD:topic");
        Assert.False(await _main.HasLandedAsync(Checkout, tip, CancellationToken.None));

        await Save(Other, "src/two/b.cs", "2");
        await Git(Other, "fetch", "-q");
        await Git(Other, "merge", "-q", squash ? "--squash" : "--no-edit", "origin/topic");
        if (squash) await Git(Other, "commit", "-q", "-m", "squashed");
        await Save(Other, "src/three/c.cs", "changed again by somebody else");
        await Git(Other, "push", "-q", "origin", "main");
        await _main.ReadAsync(Checkout, null, CancellationToken.None);
        Assert.True(await _main.HasLandedAsync(Checkout, tip, CancellationToken.None));
    }

    [Fact]
    public async Task An_item_whose_agent_worked_on_a_branch_of_its_own_holds_its_files_until_that_branch_is_on_main()
    {
        var first = await NewRepos();
        var folders = new Dictionary<string, string>();
        var s = new BacklogService(new BacklogStore(null), _time, 5, plansFirst: true)
        {
            NudgeOnChange = false,
            InstanceId = "daemon-1",
            IsLive = _ => true,
            Worktrees = new GitBacklogWorktrees(),
            Main = _main,
            ProjectRoot = _ => Checkout,
            // The third is long gone: merged and removed everywhere.
            BranchesOf = _ => ["main", "own", "gone"],
            Start = (item, _, cwd, _) =>
            {
                folders[item.Id] = cwd;
                return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
            },
        };
        var id = s.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, "do it", null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        var now = _time.GetUtcNow().UtcDateTime;
        Assert.Null(s.SetPlan(id, new WorkPlan { Revision = 0, Summary = "x", Touches = ["src/one"], CheckedCommit = first, CheckedAt = now, WrittenBy = "agent", WrittenAt = now }, 0).Problem);
        await s.TickAsync(CancellationToken.None);

        var own = Path.Combine(_temp.Path, "own");
        await Git(folders[id], "worktree", "add", "-q", "-b", "own", own, "origin/main");
        await Save(own, "src/four/d.cs", "4");
        await Git(own, "push", "-q", "origin", "own");
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(["src/four/d.cs"], s.Store.Get(id)!.ChangedPaths);

        s.OnExited("p-" + id, 0);
        Assert.True(await s.SettledAsync(TimeSpan.FromSeconds(60)));
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(BacklogLanding.Waiting, s.Store.Get(id)!.Landing);

        await Git(Other, "fetch", "-q");
        await Git(Other, "merge", "-q", "origin/own");
        await Git(Other, "push", "-q", "origin", "main");
        _time.Advance(BacklogMain.FetchEvery);
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(BacklogLanding.Landed, s.Store.Get(id)!.Landing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_item_that_changes_nothing_is_over_when_its_agent_is_unless_it_changed_something(bool wrote)
    {
        var first = await NewRepos();
        var folder = "";
        var s = new BacklogService(new BacklogStore(null), _time, 5, plansFirst: true)
        {
            NudgeOnChange = false, InstanceId = "daemon-1", IsLive = _ => true, Worktrees = new GitBacklogWorktrees(), Main = _main,
            ProjectRoot = _ => Checkout,
            Start = (item, _, cwd, _) =>
            {
                folder = cwd;
                return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
            },
        };
        var id = s.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, "report", null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        var now = _time.GetUtcNow().UtcDateTime;
        Assert.Null(s.SetPlan(id, new WorkPlan { Revision = 0, Summary = "x", Touches = [], ChangesNothing = true, CheckedCommit = first, CheckedAt = now, WrittenBy = "agent", WrittenAt = now }, 0).Problem);
        await s.TickAsync(CancellationToken.None);
        if (wrote) await Save(folder, "src/one/a.cs", "changed");

        s.OnExited("p-" + id, 0);
        Assert.True(await s.SettledAsync(TimeSpan.FromSeconds(60)));
        // The look at its folder says so already; no later look at main is waited for.
        Assert.Equal(wrote ? BacklogLanding.Waiting : BacklogLanding.Landed, s.Store.Get(id)!.Landing);
        await s.WatchAsync(CancellationToken.None);
        var ended = s.Store.Get(id)!;
        Assert.Equal((wrote ? BacklogLanding.Waiting : BacklogLanding.Landed, wrote), (ended.Landing, ended.HoldsFiles));
        Assert.Equal(wrote ? ["src/one/a.cs"] : [], ended.ChangedPaths);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_item_that_changes_nothing_whose_folder_is_gone_is_over_unless_its_agent_made_a_branch(bool branched)
    {
        var first = await NewRepos();
        var folder = "";
        var s = new BacklogService(new BacklogStore(null), _time, 5, plansFirst: true)
        {
            NudgeOnChange = false, InstanceId = "daemon-1", IsLive = _ => true, Worktrees = new GitBacklogWorktrees(), Main = _main,
            ProjectRoot = _ => Checkout, BranchesOf = _ => branched ? ["own"] : [],
            Start = (item, _, cwd, _) =>
            {
                folder = cwd;
                return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
            },
        };
        var id = s.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, "report", null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        var now = _time.GetUtcNow().UtcDateTime;
        Assert.Null(s.SetPlan(id, new WorkPlan { Revision = 0, Summary = "x", Touches = [], ChangesNothing = true, CheckedCommit = first, CheckedAt = now, WrittenBy = "agent", WrittenAt = now }, 0).Problem);
        await s.TickAsync(CancellationToken.None);
        if (branched)
        {
            var own = Path.Combine(_temp.Path, "own");
            await Git(folder, "worktree", "add", "-q", "-b", "own", own, "origin/main");
            await Save(own, "src/four/d.cs", "4");
        }
        await Git(Checkout, "worktree", "remove", "--force", folder);

        s.OnExited("p-" + id, 0);
        Assert.True(await s.SettledAsync(TimeSpan.FromSeconds(60)));
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(branched ? BacklogLanding.Waiting : BacklogLanding.Landed, s.Store.Get(id)!.Landing);
    }

    [Fact]
    public async Task What_git_does_not_answer_is_never_taken_for_landed_or_gone()
    {
        var first = await NewRepos();
        await Git(Checkout, "branch", "topic");
        Assert.Null(await _main.BranchAsync(Checkout, "nowhere", CancellationToken.None));
        Assert.Equal(first, (await _main.BranchAsync(Checkout, "topic", CancellationToken.None))!.Tip);
        // A folder git cannot read: neither "no such branch" nor "nothing changed".
        await File.WriteAllTextAsync(Path.Combine(Checkout, ".git", "config"), "[broken");
        Assert.Equal(new WorkDone(null, BacklogMain.Everything, false), await _main.BranchAsync(Checkout, "topic", CancellationToken.None));
        Assert.Equal(new WorkDone(null, BacklogMain.Everything, false), await _main.BranchAsync(Checkout, "nowhere", CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_branch_that_is_gone_counts_with_its_last_commit(bool merged)
    {
        var first = await NewRepos();
        var branches = new List<string> { "own" };
        var folder = "";
        var s = new BacklogService(new BacklogStore(null), _time, 5, plansFirst: true)
        {
            NudgeOnChange = false, InstanceId = "daemon-1", IsLive = _ => true, Worktrees = new GitBacklogWorktrees(), Main = _main,
            ProjectRoot = _ => Checkout, BranchesOf = _ => branches,
            Start = (item, _, cwd, _) =>
            {
                folder = cwd;
                return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
            },
        };
        var id = s.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, "do it", null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        var now = _time.GetUtcNow().UtcDateTime;
        Assert.Null(s.SetPlan(id, new WorkPlan { Revision = 0, Summary = "x", Touches = ["src/one"], CheckedCommit = first, CheckedAt = now, WrittenBy = "agent", WrittenAt = now }, 0).Problem);
        await s.TickAsync(CancellationToken.None);
        var own = Path.Combine(_temp.Path, "own");
        await Git(folder, "worktree", "add", "-q", "-b", "own", own, "origin/main");
        var tip = await Save(own, "src/four/d.cs", "4");
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(tip, s.Store.Get(id)!.BranchTips!["own"]);

        if (merged)
        {
            await Git(own, "push", "-q", "origin", "own:main");
            _time.Advance(BacklogMain.FetchEvery);
        }
        await Git(folder, "worktree", "remove", "--force", own);
        await Git(folder, "branch", "-q", "-D", "own");
        s.OnExited("p-" + id, 0);
        Assert.True(await s.SettledAsync(TimeSpan.FromSeconds(60)));
        await s.WatchAsync(CancellationToken.None);
        // Thrown away unmerged is the user's to say: it is not on main.
        Assert.Equal(merged ? BacklogLanding.Landed : BacklogLanding.Waiting, s.Store.Get(id)!.Landing);
        // What is on main can no longer clash with a plan as this item's own work: main's changes are compared with the plans.
        IReadOnlyList<string> left = merged ? [] : ["src/four/d.cs"];
        Assert.Equal(left, s.Store.Get(id)!.ChangedPaths);
    }

    [Fact]
    public async Task A_branch_changed_after_the_agents_folder_is_gone_counts_with_what_was_merged()
    {
        var first = await NewRepos();
        var folder = "";
        var s = new BacklogService(new BacklogStore(null), _time, 5, plansFirst: true)
        {
            NudgeOnChange = false, InstanceId = "daemon-1", IsLive = _ => true, Worktrees = new GitBacklogWorktrees(), Main = _main,
            ProjectRoot = _ => Checkout, BranchesOf = _ => ["own"],
            Start = (item, _, cwd, _) =>
            {
                folder = cwd;
                return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
            },
        };
        var id = s.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, "do it", null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        var now = _time.GetUtcNow().UtcDateTime;
        Assert.Null(s.SetPlan(id, new WorkPlan { Revision = 0, Summary = "x", Touches = ["src/one"], CheckedCommit = first, CheckedAt = now, WrittenBy = "agent", WrittenAt = now }, 0).Problem);
        await s.TickAsync(CancellationToken.None);
        var own = Path.Combine(_temp.Path, "own");
        await Git(folder, "worktree", "add", "-q", "-b", "own", own, "origin/main");
        await Save(own, "src/four/d.cs", "4");
        s.OnExited("p-" + id, 0);
        Assert.True(await s.SettledAsync(TimeSpan.FromSeconds(60)));
        Assert.False(Directory.Exists(folder));

        var reviewed = await Save(own, "src/four/d.cs", "better");
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(reviewed, s.Store.Get(id)!.BranchTips!["own"]);

        await Git(own, "push", "-q", "origin", "own:refs/heads/topic");
        await Git(Other, "fetch", "-q");
        await Git(Other, "merge", "-q", "--squash", "origin/topic");
        await Git(Other, "commit", "-q", "-m", "squashed");
        await Git(Other, "push", "-q", "origin", "main");
        await Git(Checkout, "worktree", "remove", "--force", own);
        await Git(Checkout, "branch", "-q", "-D", "own");
        _time.Advance(BacklogMain.FetchEvery);
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(BacklogLanding.Landed, s.Store.Get(id)!.Landing);
    }

    [Fact]
    public async Task Commits_made_after_the_agent_ended_are_not_landed_with_the_older_ones()
    {
        var first = await NewRepos();
        var folder = "";
        var s = new BacklogService(new BacklogStore(null), _time, 5, plansFirst: true)
        {
            NudgeOnChange = false, InstanceId = "daemon-1", IsLive = _ => true, Main = _main, ProjectRoot = _ => Checkout,
            Worktrees = new KeepsFolders(), Start = (item, _, cwd, _) =>
            {
                folder = cwd;
                return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
            },
        };
        var id = s.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, "do it", null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        var now = _time.GetUtcNow().UtcDateTime;
        Assert.Null(s.SetPlan(id, new WorkPlan { Revision = 0, Summary = "x", Touches = ["src/one"], CheckedCommit = first, CheckedAt = now, WrittenBy = "agent", WrittenAt = now }, 0).Problem);
        await s.TickAsync(CancellationToken.None);
        await Save(folder, "src/one/a.cs", "better");
        await Git(folder, "push", "-q", "origin", "HEAD:main");
        s.OnExited("p-" + id, 0);
        Assert.True(await s.SettledAsync(TimeSpan.FromSeconds(60)));
        // Somebody goes on in the folder it left.
        var later = await Save(folder, "src/one/a.cs", "better still");
        _time.Advance(BacklogMain.FetchEvery);
        await s.WatchAsync(CancellationToken.None);
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(BacklogLanding.Waiting, s.Store.Get(id)!.Landing);

        await Git(folder, "push", "-q", "origin", "HEAD:main");
        _time.Advance(BacklogMain.FetchEvery);
        await s.WatchAsync(CancellationToken.None);
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal((BacklogLanding.Landed, later), (s.Store.Get(id)!.Landing, s.Store.Get(id)!.Tip));
    }

    /// <summary>The real copies, but one its agent has left stays.</summary>
    private sealed class KeepsFolders : IBacklogWorktrees
    {
        private readonly GitBacklogWorktrees _real = new();
        public Task<BacklogWorktree?> CreateAsync(string checkout, string itemId, CancellationToken ct, Func<BacklogWorktree, bool>? record = null, string? at = null) =>
            _real.CreateAsync(checkout, itemId, ct, record, at);
        public Task<string> CleanupAsync(BacklogWorktree worktree, CancellationToken ct) => Task.FromResult("kept: in use");
    }

    [Fact]
    public async Task An_item_that_landed_makes_room_for_the_next_one_which_works_on_the_new_main()
    {
        var first = await NewRepos();
        var live = new HashSet<string>();
        var folders = new Dictionary<string, string>();
        var s = new BacklogService(new BacklogStore(null), _time, 5, plansFirst: true)
        {
            NudgeOnChange = false,
            InstanceId = "daemon-1",
            IsLive = live.Contains,
            Worktrees = new GitBacklogWorktrees(),
            Main = _main,
            ProjectRoot = _ => Checkout,
            Start = (item, _, cwd, _) =>
            {
                folders[item.Id] = cwd;
                live.Add("p-" + item.Id);
                return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
            },
        };
        string Add(params string[] touches)
        {
            _time.Advance(TimeSpan.FromMilliseconds(1));
            var id = s.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, "do it", null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
            var now = _time.GetUtcNow().UtcDateTime;
            Assert.Null(s.SetPlan(id, new WorkPlan { Revision = 0, Summary = "x", Touches = touches, CheckedCommit = first, CheckedAt = now, WrittenBy = "agent", WrittenAt = now }, 0).Problem);
            return id;
        }
        string State(string id) => s.Store.Get(id)!.State;

        var (one, two) = (Add("src/one"), Add("src/one/a.cs", "src/one/b.cs", "src/one/c.cs", "src/one/d.cs", "src/two"));
        Assert.Equal((BacklogStates.Ready, BacklogStates.Entered), (State(one), State(two)));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, State(one));

        var tip = await Save(folders[one], "src/one/a.cs", "better");
        await Git(folders[one], "push", "-q", "origin", "HEAD:topic");
        s.OnExited("p-" + one, 0);
        live.Clear();
        Assert.True(await s.SettledAsync(TimeSpan.FromSeconds(60)));
        // Pushed is not merged: its worktree stays for whoever brings it to main.
        Assert.Equal((tip, "kept: 1 commit not on main"), (s.Store.Get(one)!.Tip, s.Store.Get(one)!.WorktreeState));
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Entered, State(two));

        await Git(Other, "fetch", "-q");
        await Git(Other, "merge", "-q", "origin/topic");
        await Git(Other, "push", "-q", "origin", "main");
        _time.Advance(BacklogMain.FetchEvery);
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(BacklogLanding.Landed, s.Store.Get(one)!.Landing);
        // What it waited for changed the very files its plan is about: it is checked again first.
        Assert.Equal((BacklogStates.Entered, NotReady.CodeChanged), (State(two), s.NotReadyBecause(s.Store.Get(two)!)!.Why));
    }

    /// <summary>A service with one item at work in a copy of <paramref name="first"/>, whose agent does what <paramref name="facts"/> says.</summary>
    private async Task<(BacklogService Service, string Id, string Folder)> OneAtWork(string first, Func<BacklogAgentFacts?> facts, params string[] branches)
    {
        var folder = "";
        var s = new BacklogService(new BacklogStore(null), _time, 5, plansFirst: true)
        {
            NudgeOnChange = false, InstanceId = "daemon-1", IsLive = _ => true, Worktrees = new GitBacklogWorktrees(), Main = _main,
            ProjectRoot = _ => Checkout, FactsOf = _ => facts(), BranchesOf = _ => branches,
            Start = (item, _, cwd, _) =>
            {
                folder = cwd;
                return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
            },
        };
        var id = s.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, "do it", null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        var now = _time.GetUtcNow().UtcDateTime;
        Assert.Null(s.SetPlan(id, new WorkPlan { Revision = 0, Summary = "x", Touches = ["src/one"], CheckedCommit = first, CheckedAt = now, WrittenBy = "agent", WrittenAt = now }, 0).Problem);
        await s.TickAsync(CancellationToken.None);
        return (s, id, folder);
    }

    private BacklogAgentFacts Finished() => new("ready", OwnWord: true, TurnEnded: true, WakeUps: 0, Asked: false, IdleSince: _time.GetUtcNow().UtcDateTime);

    /// <summary>A look at the agents, and one at git, with main read anew.</summary>
    private async Task Look(BacklogService s, TimeSpan after)
    {
        _time.Advance(after);
        await s.TickAsync(CancellationToken.None);
        await s.WatchAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)] // its agent never said how its turn ended
    public async Task An_open_agent_that_rests_holds_nothing_once_its_work_is_on_main_and_until_something_changes(bool squash, bool said)
    {
        var first = await NewRepos();
        BacklogAgentFacts? facts = new("working", OwnWord: true);
        var (s, id, folder) = await OneAtWork(first, () => facts);
        var wait = said ? BacklogService.IdleGrace : BacklogSlot.AnswerGrace;
        await Save(folder, "src/one/a.cs", "better");
        await Git(folder, "push", "-q", "origin", "HEAD:topic");
        facts = said ? Finished() : new("ready");
        await Look(s, TimeSpan.Zero);
        await Look(s, wait);
        Assert.Null(s.Store.Get(id)!.Landing);

        await Git(Other, "fetch", "-q");
        await Git(Other, "merge", "-q", squash ? "--squash" : "--no-ff", "origin/topic");
        if (squash) await Git(Other, "commit", "-q", "-m", "squashed");
        await Git(Other, "push", "-q", "origin", "main");
        await Look(s, BacklogMain.FetchEvery);
        var item = s.Store.Get(id)!;
        Assert.Equal((BacklogStates.Running, BacklogLanding.Landed, false), (item.State, item.Landing, item.HoldsFiles));
        await Look(s, BacklogMain.FetchEvery);
        Assert.False(s.Store.Get(id)!.HoldsFiles);

        // Changed by hand, without a word from the agent.
        await File.WriteAllTextAsync(Path.Combine(folder, "src/one/a.cs"), "better still");
        await Look(s, BacklogMain.FetchEvery);
        await Look(s, BacklogMain.FetchEvery);
        Assert.Equal((null, true), (s.Store.Get(id)!.Landing, s.Store.Get(id)!.HoldsFiles));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)] // it took main over
    [InlineData(true, true)] // and had a file there for a while that it never committed
    public async Task An_open_agent_with_nothing_to_show_holds_its_files_until_the_user_says_that_it_is_done(bool pulled, bool touched)
    {
        var first = await NewRepos();
        // Only its screen says that its turn is over: it may not have begun.
        var facts = new BacklogAgentFacts("ready");
        var (s, id, folder) = await OneAtWork(first, () => facts);
        if (touched)
        {
            var scratch = Path.Combine(folder, "scratch.txt");
            await File.WriteAllTextAsync(scratch, "x");
            await Look(s, TimeSpan.Zero);
            Assert.Contains("scratch.txt", s.Store.Get(id)!.ChangedPaths!);
            File.Delete(scratch);
        }
        await Save(Other, "src/two/b.cs", "2");
        await Save(Other, "src/two/c.cs", "3");
        await Git(Other, "push", "-q", "origin", "main~1:main");
        if (pulled) await Git(folder, "pull", "-q", "--ff-only", "origin", "main");
        await Git(Other, "push", "-q", "origin", "main");
        await Look(s, TimeSpan.Zero);
        await Look(s, BacklogService.IdleGrace);
        await Look(s, BacklogSlot.AnswerGrace);
        Assert.Equal((null, true), (s.Store.Get(id)!.Landing, s.Store.Get(id)!.HoldsFiles));

        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(id, BacklogLanding.Landed));
        await Look(s, BacklogMain.FetchEvery);
        Assert.False(s.Store.Get(id)!.HoldsFiles);
        // It committed something after that.
        await Save(folder, "src/one/a.cs", "more");
        await Look(s, BacklogMain.FetchEvery);
        Assert.True(s.Store.Get(id)!.HoldsFiles);
    }

    [Theory]
    [InlineData("finished", "nothing", true)]
    [InlineData("asks", "nothing", true)]
    [InlineData("asks", "merged", true)]
    [InlineData("prompt", "merged", true)]
    [InlineData("waits", "merged", true)]
    [InlineData("helpers", "merged", false)] // agents of its own work on
    [InlineData("asks", "unmerged", false)]
    [InlineData("asks", "uncommitted", false)]
    [InlineData("finished", "uncommitted", false)]
    public async Task An_open_agent_whose_turn_is_over_keeps_nobody_waiting_with_nothing_left_off_main(string how, string work, bool free)
    {
        var first = await NewRepos();
        BacklogAgentFacts? facts = new("working", OwnWord: true);
        var (s, id, folder) = await OneAtWork(first, () => facts);
        if (work is "merged" or "unmerged") await Save(folder, "src/one/a.cs", "better");
        if (work == "merged")
        {
            await Look(s, TimeSpan.Zero);
            await Git(folder, "push", "-q", "origin", "HEAD:main");
        }
        if (work == "uncommitted") await File.WriteAllTextAsync(Path.Combine(folder, "src/one/a.cs"), "better");
        var waits = new BacklogAgentFacts("working", InBackground: true, OwnWord: true, Behind: true, QuietSince: _time.GetUtcNow().UtcDateTime, WaitsFor: "a run elsewhere");
        facts = how switch
        {
            "asks" => Finished() with { Asked = true },
            "prompt" => new("needs-input", OwnWord: true, QuietSince: waits.QuietSince),
            "waits" => waits,
            "helpers" => waits with { Helpers = true },
            _ => Finished(),
        };
        await Look(s, TimeSpan.Zero);
        Assert.True(s.Store.Get(id)!.HoldsFiles);
        await Look(s, BacklogSlot.AnswerGrace);
        await Look(s, BacklogMain.FetchEvery);
        Assert.Equal((BacklogStates.Running, !free), (s.Store.Get(id)!.State, s.Store.Get(id)!.HoldsFiles));

        // One that needs its work still waits for an agent that asks before it has done anything.
        var now = _time.GetUtcNow().UtcDateTime;
        var needs = s.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, "do it", null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        var head = (await _main.ReadAsync(folder, null, CancellationToken.None)).Head!;
        Assert.Null(s.SetPlan(needs, new WorkPlan { Revision = 0, Summary = "x", Touches = ["src/two"], DependsOn = [id], CheckedCommit = head, CheckedAt = now, WrittenBy = "agent", WrittenAt = now }, 0).Problem);
        Assert.Equal(free && (how, work) != ("asks", "nothing") ? BacklogStates.Ready : BacklogStates.Entered, s.Store.Get(needs)!.State);

        if (!free) return;
        facts = new("working", OwnWord: true);
        await s.TickAsync(CancellationToken.None);
        Assert.True(s.Store.Get(id)!.HoldsFiles);
    }

    [Fact]
    public async Task Work_seen_on_a_branch_the_agent_made_itself_counts_as_its_own_when_main_goes_forward_to_it()
    {
        var first = await NewRepos();
        var facts = Finished();
        var (s, id, folder) = await OneAtWork(first, () => facts, "own");
        var own = Path.Combine(_temp.Path, "own");
        await Git(folder, "worktree", "add", "-q", "-b", "own", own, "origin/main");
        await Save(own, "src/one/a.cs", "better");
        await Look(s, TimeSpan.Zero);
        Assert.True(s.Store.Get(id)!.HoldsFiles);
        // No merge: main is that very commit now, and nothing in git says any more that it was made beside it.
        await Git(own, "push", "-q", "origin", "own:main");
        await Look(s, BacklogService.IdleGrace);
        await Look(s, BacklogMain.FetchEvery);
        Assert.Equal((BacklogStates.Running, BacklogLanding.Landed), (s.Store.Get(id)!.State, s.Store.Get(id)!.Landing));
    }

    [Theory]
    [InlineData("exit")] // told to exit, it looks as if it went on for a moment
    [InlineData("exit, folder gone")]
    [InlineData("exit, commits")]
    public async Task What_was_said_of_an_agent_outlives_its_exit_and_the_next_item_may_have_its_files(string how)
    {
        var first = await NewRepos();
        BacklogAgentFacts? facts = Finished();
        var (s, id, folder) = await OneAtWork(first, () => facts);
        // Not on main, so only the word frees it.
        await Save(folder, "src/one/a.cs", "better");
        await Look(s, TimeSpan.Zero);
        await Look(s, BacklogService.IdleGrace);
        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(id, BacklogLanding.Landed));
        if (how.EndsWith("gone")) await Git(Checkout, "worktree", "remove", "--force", folder);
        else await Look(s, BacklogMain.FetchEvery);
        Assert.False(s.Store.Get(id)!.HoldsFiles);
        facts = null;
        await s.TickAsync(CancellationToken.None);
        Assert.True(s.Store.Get(id)!.HoldsFiles);
        if (how.EndsWith("commits")) await Save(folder, "src/one/a.cs", "more");
        s.OnExited("p-" + id, 0);
        using var hang = TestTimeouts.HangToken();
        while (s.Store.Get(id)!.WorktreeState == "active") await Task.Delay(10, hang.Token);

        var now = _time.GetUtcNow().UtcDateTime;
        var next = s.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, "do it", null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        Assert.Null(s.SetPlan(next, new WorkPlan { Revision = 0, Summary = "x", Touches = ["src/one/a.cs", "src/one/b.cs", "src/one/c.cs", "src/one/d.cs"], CheckedCommit = first, CheckedAt = now, WrittenBy = "agent", WrittenAt = now }, 0).Problem);
        Assert.Equal(how.EndsWith("commits") ? BacklogStates.Entered : BacklogStates.Ready, s.Store.Get(next)!.State);
    }

    [Theory]
    [InlineData("nothing")]
    // It did something after the user spoke, and its terminal ended before anybody saw that.
    [InlineData("commits")]
    [InlineData("edits")] // a file it had changed before
    public async Task What_the_user_said_of_an_open_agent_stands_at_its_end_only_if_nothing_was_done_since(string then)
    {
        var first = await NewRepos();
        var facts = Finished();
        var (s, id, folder) = await OneAtWork(first, () => facts);
        var wentOn = then != "nothing";
        await Save(folder, "src/one/a.cs", "better");
        await Look(s, TimeSpan.Zero);
        await Look(s, BacklogService.IdleGrace);
        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(id, BacklogLanding.Landed));
        await Look(s, BacklogMain.FetchEvery);
        Assert.False(s.Store.Get(id)!.HoldsFiles);
        if (then == "commits") await Save(folder, "src/one/a.cs", "more");
        if (then == "edits") await File.WriteAllTextAsync(Path.Combine(folder, "src/one/a.cs"), "more");
        s.OnExited("p-" + id, 0);
        using var hang = TestTimeouts.HangToken();
        // Held until its folder was looked at; that is where it is cleaned up.
        while (s.Store.Get(id)!.WorktreeState == "active") await Task.Delay(10, hang.Token);
        Assert.Equal((BacklogStates.Finished, wentOn ? BacklogLanding.Waiting : BacklogLanding.Landed), (s.Store.Get(id)!.State, s.Store.Get(id)!.Landing));
        await Look(s, BacklogMain.FetchEvery);
        Assert.Equal(wentOn, s.Store.Get(id)!.HoldsFiles);
    }

    // ---- an item holds its open work only -----------------------------------------------------------------------------

    /// <summary>Brings a branch of the checkout to the remote's main, as one commit or with a merge.</summary>
    private async Task Merge(string folder, string commit, bool squash)
    {
        await Git(folder, "push", "-q", "--force", "origin", commit + ":refs/heads/topic");
        await Git(Other, "fetch", "-q");
        await Git(Other, "merge", "-q", squash ? "--squash" : "--no-ff", "origin/topic");
        if (squash) await Git(Other, "commit", "-q", "-m", "squashed");
        await Git(Other, "push", "-q", "origin", "main");
    }

    private static string Lines(string first, string last) => first + "\n" + string.Concat(Enumerable.Range(0, 20).Select(i => i + "\n")) + last + "\n";

    [Fact]
    public async Task What_a_branch_took_over_from_main_is_not_its_own_however_old_the_local_main_is()
    {
        var first = await NewRepos();
        var wt = (await new GitBacklogWorktrees().CreateAsync(Checkout, "bl_one", CancellationToken.None, at: first))!;
        await Save(wt.Path, "src/three/c.cs", "3");
        for (var i = 0; i < 4; i++) await Save(Other, $"src/two/{i}.cs", "2");
        await Git(Other, "push", "-q", "origin", "main");
        await Git(wt.Path, "fetch", "-q");
        await Git(wt.Path, "merge", "-q", "--no-edit", "origin/main");
        await Git(wt.Path, "branch", "own");

        Assert.Equal(first, await Git(Checkout, "rev-parse", "refs/heads/main"));
        Assert.Equal(["src/three/c.cs"], (await _main.WorkAsync(wt.Path, CancellationToken.None))!.Paths);
        Assert.Equal(["src/three/c.cs"], (await _main.BranchAsync(Checkout, "own", CancellationToken.None))!.Paths);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_side_branch_that_was_squashed_into_main_holds_nothing_while_its_agent_works_on(bool removed)
    {
        var first = await NewRepos();
        var (s, id, folder) = await OneAtWork(first, () => new("working", OwnWord: true), "own");
        var own = Path.Combine(_temp.Path, "own");
        await Git(folder, "worktree", "add", "-q", "-b", "own", own, "origin/main");
        await Save(own, "src/four/a.cs", "4");
        await Save(own, "src/four/b.cs", "4");
        await Save(folder, "src/one/a.cs", "better");
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(["src/four/a.cs", "src/four/b.cs", "src/one/a.cs"], s.Store.Get(id)!.ChangedPaths);

        await Merge(own, "own", squash: true);
        if (removed)
        {
            await Git(folder, "worktree", "remove", "--force", own);
            await Git(folder, "branch", "-q", "-D", "own");
        }
        await Look(s, BacklogMain.FetchEvery);
        await Look(s, TimeSpan.Zero);
        Assert.Equal(["src/one/a.cs"], s.Store.Get(id)!.ChangedPaths);
    }

    [Fact]
    public async Task A_trial_merge_of_work_that_has_landed_holds_nothing()
    {
        await NewRepos();
        await Save(Other, "src/both.cs", Lines("first", "last"));
        await Git(Other, "push", "-q", "origin", "main");
        await Git(Checkout, "fetch", "-q");
        var work = Path.Combine(_temp.Path, "work");
        await Git(Checkout, "worktree", "add", "-q", "-b", "fix", work, "origin/main");
        await Save(work, "src/both.cs", Lines("first", "fixed"));
        await Save(work, "src/fix.cs", "1");
        // Main goes on twice in the same file; the trial takes over only the first, so main never has the file as the trial does.
        await Save(Other, "src/both.cs", Lines("second", "last"));
        await Save(Other, "src/two.cs", "1");
        await Git(Other, "push", "-q", "origin", "main");
        await Git(work, "checkout", "-q", "-b", "trial");
        await Git(work, "pull", "-q", "--no-rebase", "--no-edit", "origin", "main");
        await Save(Other, "src/both.cs", Lines("third", "last"));
        await Merge(work, "fix", squash: false);
        await Git(Checkout, "fetch", "-q");
        Assert.NotEqual(1, (await Git(Checkout, "merge-base", "--all", "trial", "origin/main")).Split('\n').Length);

        var trial = (await _main.BranchAsync(Checkout, "trial", CancellationToken.None))!;
        Assert.Empty(trial.Paths);
        Assert.True(await _main.HasLandedAsync(Checkout, trial.Tip!, CancellationToken.None, filesOnly: true));
        // What the merge made of the file is nowhere else: whoever may delete the branch is told so.
        Assert.False(await _main.HasLandedAsync(Checkout, trial.Tip!, CancellationToken.None));

        // A commit of its own on top is open, and alone.
        var more = await Save(work, "src/more.cs", "1");
        Assert.Equal(["src/more.cs"], (await _main.BranchAsync(Checkout, "trial", CancellationToken.None))!.Paths);
        Assert.False(await _main.HasLandedAsync(Checkout, more, CancellationToken.None, filesOnly: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the user's own settings, which change what git prints
    public async Task What_somebody_wrote_in_a_merge_is_open_work(bool settings)
    {
        var first = await NewRepos();
        if (settings)
        {
            foreach (var (name, value) in new[] { ("log.diffMerges", "off"), ("log.follow", "true"), ("color.ui", "always"), ("diff.relative", "true"), ("log.showSignature", "true") })
                await Git(Checkout, "config", name, value);
        }
        var wt = (await new GitBacklogWorktrees().CreateAsync(Checkout, "bl_one", CancellationToken.None, at: first))!;
        var one = await Save(wt.Path, "src/three/c.cs", "3");
        await Save(Other, "src/two/b.cs", "2");
        await Git(Other, "push", "-q", "origin", "main");
        await Git(wt.Path, "fetch", "-q");
        await Git(wt.Path, "merge", "-q", "--no-commit", "origin/main");
        await File.WriteAllTextAsync(Path.Combine(wt.Path, "src/one/a.cs"), "adapted");
        // No file of Windows has a quote in its name.
        string[] quoted = OperatingSystem.IsWindows() ? [] : ["src/one/\"new\".cs"];
        foreach (var name in quoted) await File.WriteAllTextAsync(Path.Combine(wt.Path, name), "1");
        var tip = await Save(wt.Path, "src/one/new ü.cs", "1");
        await Merge(wt.Path, one, squash: false);
        await Git(Checkout, "fetch", "-q");

        Assert.Equal([.. quoted, "src/one/a.cs", "src/one/new ü.cs"], (await _main.WorkAsync(wt.Path, CancellationToken.None))!.Paths);
        Assert.False(await _main.HasLandedAsync(Checkout, tip, CancellationToken.None, filesOnly: true));
    }

    [Fact]
    public async Task A_merged_pull_request_frees_its_files_though_main_has_them_otherwise_and_the_folder_still_stands_on_its_branch()
    {
        var first = await NewRepos();
        var (s, id, folder) = await OneAtWork(first, () => new("working", OwnWord: true), "own");
        await Git(folder, "switch", "-q", "-c", "own");
        var tip = await Save(folder, "src/one/a.cs", "better");
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(["src/one/a.cs"], s.Store.Get(id)!.ChangedPaths);
        // Put together with what main had: that version was never on the branch.
        await Save(Other, "src/one/a.cs", "better, and more");
        await Git(Other, "push", "-q", "origin", "main");
        _main.Merged.Hear(await Git(Checkout, "rev-parse", "--path-format=absolute", "--git-common-dir"), new GitHubWork(GitHubWorkStates.Ok, DefaultBranch: "main")
        {
            Merged = [new(7, "Own", "own", null, 0, _time.GetUtcNow().ToUnixTimeMilliseconds(), false) { Base = "main", HeadCommit = tip }],
        }, new HashSet<string> { "own" });
        await Look(s, BacklogMain.FetchEvery);
        await Look(s, TimeSpan.Zero);
        Assert.Empty(s.Store.Get(id)!.ChangedPaths!);
    }

    [Fact]
    public async Task A_finished_item_whose_folder_is_gone_holds_what_is_open_and_nothing_once_all_has_landed()
    {
        var first = await NewRepos();
        var (s, id, folder) = await OneAtWork(first, () => new("working", OwnWord: true), "own");
        var one = await Save(folder, "src/one/a.cs", "better");
        await Save(folder, "src/one/b.cs", "new");
        var own = Path.Combine(_temp.Path, "own");
        await Git(folder, "worktree", "add", "-q", "-b", "own", own, "origin/main");
        await Save(own, "src/four/d.cs", "4");
        await s.WatchAsync(CancellationToken.None);
        var (tip, last) = (s.Store.Get(id)!.Tip!, s.Store.Get(id)!.BranchTips!["own"]);
        s.OnExited("p-" + id, 0);
        Assert.True(await s.SettledAsync(TimeSpan.FromSeconds(60)));
        await Git(Checkout, "worktree", "remove", "--force", folder);
        await Git(Checkout, "worktree", "remove", "--force", own);
        await Git(Checkout, "branch", "-q", "-D", "own");

        // Its first commit lands alone, and somebody changes that file before the next does: no commit of main ever has all of it.
        await Merge(Checkout, one, squash: true);
        await Save(Other, "src/one/a.cs", "by somebody else");
        await Look(s, BacklogMain.FetchEvery);
        await Look(s, TimeSpan.Zero);
        Assert.Equal((BacklogLanding.Waiting, "src/four/d.cs|src/one/b.cs"), (s.Store.Get(id)!.Landing, string.Join('|', s.Store.Get(id)!.ChangedPaths!)));

        await Save(Other, "src/one/b.cs", "new");
        await Merge(Checkout, last, squash: true);
        await Look(s, BacklogMain.FetchEvery);
        Assert.Equal((BacklogLanding.Landed, false, tip), (s.Store.Get(id)!.Landing, s.Store.Get(id)!.HoldsFiles, s.Store.Get(id)!.Tip));
    }

    /// <summary>
    /// One agent at work on <c>docs</c>, and an item whose start came to nothing after a look at its folder. Its folder and branch are gone, so only the record is left.
    /// </summary>
    private async Task<(BacklogService Service, string Id)> OneWhoseStartCameToNothing(Func<string, Task> inItsFolder)
    {
        var first = await NewRepos();
        var (folder, second) = ("", "");
        BacklogService s = null!;
        s = new BacklogService(new BacklogStore(null), _time, 5, plansFirst: true)
        {
            NudgeOnChange = false, InstanceId = "daemon-1", IsLive = pid => pid.StartsWith("p-", StringComparison.Ordinal), Worktrees = new GitBacklogWorktrees(), Main = _main, ProjectRoot = _ => Checkout,
            Start = async (item, _, cwd, _) =>
            {
                if (item.Id != second) return BacklogStartResult.Started("p-" + item.Id);
                folder = cwd;
                await inItsFolder(cwd);
                await s.WatchAsync(CancellationToken.None);
                return BacklogStartResult.Waiting(BacklogWaits.NoSession, "not now");
            },
        };
        string Add(string touches)
        {
            _time.Advance(TimeSpan.FromMilliseconds(1));
            var id = s.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, "do it", null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
            var now = _time.GetUtcNow().UtcDateTime;
            Assert.Null(s.SetPlan(id, new WorkPlan { Revision = 0, Summary = "x", Touches = [touches], CheckedCommit = first, CheckedAt = now, WrittenBy = "agent", WrittenAt = now }, 0).Problem);
            return id;
        }
        var one = Add("docs/a.md");
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, s.Store.Get(one)!.State);
        second = Add("src/one/a.cs");
        for (var i = 0; i < 3 && folder.Length == 0; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            await s.TickAsync(CancellationToken.None);
        }
        Assert.NotEqual("", folder);
        // It takes its folder away itself, where nothing in it is off main.
        Assert.True(await s.SettledAsync(TimeSpan.FromSeconds(60)));
        var branch = s.Store.Get(second)!.Worktree!.Branch;
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        await Git(Checkout, "worktree", "prune");
        if ((await Git(Checkout, "branch", "--list", branch)).Length > 0) await Git(Checkout, "branch", "-q", "-D", branch);
        return (s, second);
    }

    [Fact]
    public async Task An_item_whose_start_came_to_nothing_holds_no_files_once_its_branch_is_gone()
    {
        // Git can't list the files of a folder that is still being made, so all of the repository goes on record.
        var (s, id) = await OneWhoseStartCameToNothing(async folder =>
            await File.WriteAllTextAsync(Path.GetFullPath(await Git(folder, "rev-parse", "--git-path", "index"), folder), "half made"));
        var before = s.Store.Get(id)!;
        Assert.Equal((BacklogStates.Entered, BacklogMain.Everything[0], NotReady.Overlaps), (before.State, Assert.Single(before.ChangedPaths!), s.NotReadyBecause(before)!.Why));

        await s.WatchAsync(CancellationToken.None);
        Assert.Empty(s.Store.Get(id)!.ChangedPaths!);
        Assert.Equal(BacklogStates.Ready, s.Store.Get(id)!.State);
    }

    [Fact]
    public async Task An_item_whose_start_came_to_nothing_holds_recorded_work_until_it_is_on_main()
    {
        var tip = "";
        var (s, id) = await OneWhoseStartCameToNothing(async folder => tip = await Save(folder, "src/four/d.cs", "4"));
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal((tip, "src/four/d.cs"), (s.Store.Get(id)!.Tip, Assert.Single(s.Store.Get(id)!.ChangedPaths!)));

        await Merge(Checkout, tip, squash: false);
        _time.Advance(BacklogMain.FetchEvery);
        // The first look brings main here.
        await s.WatchAsync(CancellationToken.None);
        await s.WatchAsync(CancellationToken.None);
        Assert.Empty(s.Store.Get(id)!.ChangedPaths!);
    }

    [Fact]
    public async Task A_file_changed_again_after_it_was_merged_is_open_and_a_deleted_one_is_until_main_deletes_it()
    {
        var first = await NewRepos();
        var wt = (await new GitBacklogWorktrees().CreateAsync(Checkout, "bl_one", CancellationToken.None, at: first))!;
        var one = await Save(wt.Path, "src/three/c.cs", "3");
        await Merge(wt.Path, one, squash: true);
        await Save(wt.Path, "src/three/c.cs", "4");
        File.Delete(Path.Combine(wt.Path, "src/one/a.cs"));
        await Git(wt.Path, "commit", "-q", "-a", "-m", "removed");
        await Git(Checkout, "fetch", "-q");
        Assert.Equal(["src/one/a.cs", "src/three/c.cs"], (await _main.WorkAsync(wt.Path, CancellationToken.None))!.Paths);

        File.Delete(Path.Combine(Other, "src/one/a.cs"));
        await Git(Other, "commit", "-q", "-a", "-m", "removed");
        await Git(Other, "push", "-q", "origin", "main");
        await Git(Checkout, "fetch", "-q");
        Assert.Equal(["src/three/c.cs"], (await _main.WorkAsync(wt.Path, CancellationToken.None))!.Paths);
    }

    // ---- files nobody committed ---------------------------------------------------------------------------------------

    /// <summary>An item's folder with one document of its own, and a main that went on in five other files and in that document.</summary>
    private async Task<string> DocumentBesideAMainThatWentOn()
    {
        var first = await NewRepos();
        var wt = (await new GitBacklogWorktrees().CreateAsync(Checkout, "bl_one", CancellationToken.None, at: first))!;
        await Save(wt.Path, "docs/plan.md", "the item's");
        for (var i = 0; i < 4; i++) await Save(Other, $"src/two/{i}.cs", "2");
        await Save(Other, "src/one/a.cs", "main's");
        await Save(Other, "docs/plan.md", "main's");
        await Git(Other, "push", "-q", "origin", "main");
        await Git(Checkout, "fetch", "-q");
        return wt.Path;
    }

    private static async Task MergeStops(string folder, string commit)
    {
        var r = await ProcessRunner.RunCappedAsync("git", ["-C", folder, "-c", "user.name=t", "-c", "user.email=t@example.com", "merge", "-q", "--no-edit", commit], CancellationToken.None,
            new ProcessRunner.Options { Timeout = TimeSpan.FromSeconds(60), NullStandardInput = true });
        Assert.Equal(1, r.ExitCode);
        Assert.NotEmpty(await Git(folder, "ls-files", "--unmerged"));
    }

    private async Task<WorkDone> Work(string folder) => (await _main.WorkAsync(folder, CancellationToken.None))!;

    [Fact]
    public async Task An_open_merge_of_main_holds_only_the_file_in_conflict_and_is_still_uncommitted_work()
    {
        var folder = await DocumentBesideAMainThatWentOn();
        await MergeStops(folder, "origin/main");
        var work = await Work(folder);
        Assert.Equal(["docs/plan.md"], work.Paths);
        Assert.True(work.Uncommitted);

        // Edited by hand: in the folder alone, then in the index too; and a new file.
        var edited = Path.Combine(folder, "src/two/1.cs");
        await File.WriteAllTextAsync(edited, "adapted");
        await File.WriteAllTextAsync(Path.Combine(folder, "src/two/new.cs"), "1");
        Assert.Equal(["docs/plan.md", "src/two/1.cs", "src/two/new.cs"], (await Work(folder)).Paths);
        await Git(folder, "add", "src/two/1.cs");
        Assert.Equal(["docs/plan.md", "src/two/1.cs", "src/two/new.cs"], (await Work(folder)).Paths);

        // What is in the folder counts, not what is in the index.
        await File.WriteAllTextAsync(edited, "2");
        Assert.Equal(["docs/plan.md", "src/two/new.cs"], (await Work(folder)).Paths);
    }

    [Fact]
    public async Task An_open_merge_with_nothing_of_the_agents_own_in_it_holds_nothing_and_is_uncommitted_work()
    {
        var first = await NewRepos();
        var wt = (await new GitBacklogWorktrees().CreateAsync(Checkout, "bl_one", CancellationToken.None, at: first))!;
        await Save(Other, "src/two/b.cs", "2");
        File.Delete(Path.Combine(Other, "src/one/a.cs"));
        await Git(Other, "commit", "-q", "-a", "-m", "removed");
        await Git(Other, "push", "-q", "origin", "main");
        await Git(Checkout, "fetch", "-q");
        await Git(wt.Path, "merge", "-q", "--no-ff", "--no-commit", "origin/main");

        var work = await Work(wt.Path);
        Assert.Empty(work.Paths);
        Assert.True(work.Uncommitted);
        // Main removed it, and somebody wrote it again.
        Directory.CreateDirectory(Path.Combine(wt.Path, "src/one"));
        await File.WriteAllTextAsync(Path.Combine(wt.Path, "src/one/a.cs"), "again");
        Assert.Equal(["src/one/a.cs"], (await Work(wt.Path)).Paths);
    }

    [Fact]
    public async Task An_open_merge_of_a_branch_that_is_not_on_main_holds_its_files()
    {
        var folder = await DocumentBesideAMainThatWentOn();
        await Git(Other, "checkout", "-q", "-b", "topic", "HEAD~1");
        await Save(Other, "src/four/d.cs", "4");
        await Git(Other, "push", "-q", "origin", "topic");
        await Git(Checkout, "fetch", "-q");
        await Git(folder, "merge", "-q", "--no-commit", "origin/topic");
        // The topic stands on a main before its document: only what main never had is open.
        Assert.Equal(["docs/plan.md", "src/four/d.cs"], (await Work(folder)).Paths);
    }

    [Theory]
    [InlineData(true)] // in the index as well
    [InlineData(false)]
    public async Task A_file_taken_from_main_holds_nothing_on_a_branch_without_commits(bool staged)
    {
        var first = await NewRepos();
        var wt = (await new GitBacklogWorktrees().CreateAsync(Checkout, "bl_one", CancellationToken.None, at: first))!;
        await Save(Other, "src/one/a.cs", "2");
        await Save(Other, "src/two/ü b.cs", "2");
        // Main has gone on since: an older version of its own is still its own.
        var then = await Git(Other, "rev-parse", "HEAD");
        await Save(Other, "src/one/a.cs", "3");
        await Git(Other, "push", "-q", "origin", "main");
        await Git(Checkout, "fetch", "-q");
        await Git(wt.Path, "restore", "--source", then, "--worktree", staged ? "--staged" : "--no-staged", "--", "src");
        await File.WriteAllTextAsync(Path.Combine(wt.Path, "-own.txt"), "x");

        var work = await Work(wt.Path);
        Assert.Equal(["-own.txt"], work.Paths);
        Assert.True(work.Uncommitted);
        Assert.False(work.OffMain);
    }

    [Fact]
    public async Task A_link_or_another_mode_in_place_of_mains_file_counts()
    {
        if (OperatingSystem.IsWindows()) return; // neither is in its file system for git
        var folder = await DocumentBesideAMainThatWentOn();
        await Git(folder, "restore", "--source", "origin/main", "--worktree", "--", "src/two");
        Assert.Equal(["docs/plan.md"], (await Work(folder)).Paths);
        File.SetUnixFileMode(Path.Combine(folder, "src/two/0.cs"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.Delete(Path.Combine(folder, "src/two/1.cs"));
        File.CreateSymbolicLink(Path.Combine(folder, "src/two/1.cs"), "2.cs");
        Assert.Equal(["docs/plan.md", "src/two/0.cs", "src/two/1.cs"], (await Work(folder)).Paths);
    }

    [Fact]
    public async Task Only_files_nobody_committed_cost_git_more_than_the_status_and_only_those_main_changed_are_read()
    {
        var folder = await DocumentBesideAMainThatWentOn();
        await Work(folder);
        Assert.DoesNotContain("hash-object", await AskedDuring(() => Work(folder)));
        var clean = (await AskedDuring(() => Work(folder))).Count;
        await File.WriteAllTextAsync(Path.Combine(folder, "own.txt"), "x");
        await Work(folder);
        // What main had of it is known by now, and that is nothing.
        Assert.Equal(clean, (await AskedDuring(() => Work(folder))).Count);
        await File.WriteAllTextAsync(Path.Combine(folder, "src/one/a.cs"), "x");
        Assert.Single(await AskedDuring(() => Work(folder)), "hash-object");
    }

    // ---- what a look costs, and what it may keep ----------------------------------------------------------------------

    /// <summary>The git commands started in this test's folders while <paramref name="what"/> runs, by name.</summary>
    private async Task<List<string>> AskedDuring(Func<Task> what)
    {
        var asked = new List<string>();
        void Note(string folder, IReadOnlyList<string> args)
        {
            if (!folder.StartsWith(_temp.Path, StringComparison.Ordinal)) return;
            lock (asked) asked.Add(args[0] == "-c" ? args[2] : args[0]);
        }
        RepositoryGit.Asked += Note;
        try { await what(); }
        finally { RepositoryGit.Asked -= Note; }
        return asked;
    }

    /// <summary>One item more at work beside that of <see cref="OneAtWork"/>.</summary>
    private async Task<string> AnotherAtWork(BacklogService s, string first)
    {
        _time.Advance(TimeSpan.FromMilliseconds(1));
        var id = s.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, "do more", null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        var now = _time.GetUtcNow().UtcDateTime;
        Assert.Null(s.SetPlan(id, new WorkPlan { Revision = 0, Summary = "y", Touches = ["src/two"], CheckedCommit = first, CheckedAt = now, WrittenBy = "agent", WrittenAt = now }, 0).Problem);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, s.Store.Get(id)!.State);
        return id;
    }

    [Fact]
    public async Task A_look_at_which_nothing_changed_asks_git_only_for_what_can_have_changed()
    {
        var first = await NewRepos();
        var (s, id, folder) = await OneAtWork(first, () => new("working", OwnWord: true), "own");
        await Git(Checkout, "branch", "own");
        await Save(folder, "src/one/a.cs", "better");
        var two = await AnotherAtWork(s, first);
        await Save(s.Store.Get(two)!.Worktree!.Path, "src/two/b.cs", "2");
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(["src/one/a.cs"], s.Store.Get(id)!.ChangedPaths);

        var asked = await AskedDuring(() => s.WatchAsync(CancellationToken.None));
        // The files of each folder; no branch moved, and main was fetched a moment ago.
        Assert.Equal(["status", "status"], asked);
        Assert.Equal(["src/one/a.cs"], s.Store.Get(id)!.ChangedPaths);
    }

    [Fact]
    public async Task Each_look_sees_files_commits_and_a_main_that_changed_since_the_last()
    {
        var first = await NewRepos();
        var (s, id, folder) = await OneAtWork(first, () => new("working", OwnWord: true));
        IEnumerable<string> Changed() => s.Store.Get(id)!.ChangedPaths ?? [];
        await s.WatchAsync(CancellationToken.None);
        Assert.Empty(Changed());

        await File.WriteAllTextAsync(Path.Combine(folder, "src/one/a.cs"), "edited");
        await File.WriteAllTextAsync(Path.Combine(folder, "new ü file.txt"), "x");
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(["new ü file.txt", "src/one/a.cs"], Changed());

        File.Delete(Path.Combine(folder, "new ü file.txt"));
        await Git(folder, "mv", "src/one/a.cs", "src/one/b.cs");
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(["src/one/a.cs", "src/one/b.cs"], Changed());

        await Git(folder, "reset", "-q", "--hard");
        await Save(folder, "src/one/c.cs", "3");
        await s.WatchAsync(CancellationToken.None);
        Assert.Equal(["src/one/c.cs"], Changed());

        // Main has it now, and the agent goes on from there: nothing of it is its own any more.
        await Git(folder, "push", "-q", "origin", "HEAD:main");
        await s.WatchAsync(CancellationToken.None);
        Assert.Empty(Changed());
    }

    [Fact]
    public async Task An_agent_that_takes_a_newer_main_over_during_a_look_has_made_none_of_it()
    {
        var first = await NewRepos();
        Func<Task>? between = null;
        var facts = new BacklogAgentFacts("working", OwnWord: true);
        var folders = new Dictionary<string, string>();
        var s = new BacklogService(new BacklogStore(null), _time, 5, plansFirst: true)
        {
            NudgeOnChange = false, InstanceId = "daemon-1", IsLive = _ => true, Worktrees = new GitBacklogWorktrees(), Main = _main,
            ProjectRoot = _ => Checkout, FactsOf = _ => facts,
            // Asked for the first item once its folder was read, and before the second one is.
            BranchesOf = _ =>
            {
                Interlocked.Exchange(ref between, null)?.Invoke().Wait(TestTimeouts.Hang);
                return [];
            },
            Start = (item, _, cwd, _) =>
            {
                folders[item.Id] = cwd;
                return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
            },
        };
        await AnotherAtWork(s, first);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        var id = s.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, "do it", null, null, BacklogPriority.Low, null, null, null)).Item!.Id;
        var now = _time.GetUtcNow().UtcDateTime;
        Assert.Null(s.SetPlan(id, new WorkPlan { Revision = 0, Summary = "x", Touches = ["src/one"], CheckedCommit = first, CheckedAt = now, WrittenBy = "agent", WrittenAt = now }, 0).Problem);
        await s.TickAsync(CancellationToken.None);
        await s.WatchAsync(CancellationToken.None);

        var second = await Save(Other, "src/three/c.cs", "3");
        await Git(Other, "push", "-q", "origin", "main");
        between = () => Task.Run(() => Git(folders[id], "pull", "-q", "--ff-only", "origin", "main"));
        await s.WatchAsync(CancellationToken.None);
        Assert.Null(between);
        var item = s.Store.Get(id)!;
        Assert.Equal((second, false), (item.Tip, item.Worked));
        Assert.Empty(item.ChangedPaths ?? []);
    }

    [Fact]
    public async Task An_agent_at_work_is_read_at_a_rate_and_once_its_turn_is_over_at_once()
    {
        var first = await NewRepos();
        BacklogAgentFacts? facts = new("working", OwnWord: true);
        var (s, id, folder) = await OneAtWork(first, () => facts);
        await s.WatchAsync(CancellationToken.None, BacklogService.WorkLookEvery);
        await File.WriteAllTextAsync(Path.Combine(folder, "one.txt"), "x");

        await s.WatchAsync(CancellationToken.None, BacklogService.WorkLookEvery);
        Assert.Empty(s.Store.Get(id)!.ChangedPaths ?? []);
        _time.Advance(BacklogService.WorkLookEvery);
        await s.WatchAsync(CancellationToken.None, BacklogService.WorkLookEvery);
        Assert.Equal(["one.txt"], s.Store.Get(id)!.ChangedPaths);

        await File.WriteAllTextAsync(Path.Combine(folder, "two.txt"), "x");
        facts = Finished();
        await s.TickAsync(CancellationToken.None);
        await s.WatchAsync(CancellationToken.None, BacklogService.WorkLookEvery);
        Assert.Equal(["one.txt", "two.txt"], s.Store.Get(id)!.ChangedPaths);
    }

    [Fact]
    public async Task What_git_could_not_tell_is_asked_again()
    {
        var first = await NewRepos();
        var later = await Save(Other, "src/two/b.cs", "2");
        // The checkout does not have that commit yet.
        Assert.Equal(BacklogMain.Everything, await _main.ChangedAsync(Checkout, first, later, CancellationToken.None));
        Assert.False(await _main.HasLandedAsync(Checkout, later, CancellationToken.None));
        await Git(Other, "push", "-q", "origin", "main");
        await Git(Checkout, "fetch", "-q");
        Assert.Equal(["src/two/b.cs"], await _main.ChangedAsync(Checkout, first, later, CancellationToken.None));
        Assert.True(await _main.HasLandedAsync(Checkout, later, CancellationToken.None));

        // Told once, it is not asked for again, but main is: it may be taken back there.
        Assert.Empty(await AskedDuring(() => _main.ChangedAsync(Checkout, first, later, CancellationToken.None)));
        await Git(Checkout, "update-ref", "refs/remotes/origin/main", first);
        Assert.False(await _main.HasLandedAsync(Checkout, later, CancellationToken.None));
    }

    [Fact]
    public async Task A_repository_without_all_of_its_history_is_asked_each_time()
    {
        var first = await NewRepos();
        var later = await Save(Other, "src/two/b.cs", "2");
        await Git(Other, "push", "-q", "origin", "main");
        var shallow = Path.Combine(_temp.Path, "shallow");
        await Git(_temp.Path, "clone", "-q", "--depth", "1", new Uri(Remote).AbsoluteUri, shallow);
        await Git(shallow, "fetch", "-q", "--depth", "1", "origin", first);
        Assert.False(await RepositoryGit.HoldsAsync(shallow, later, first, CancellationToken.None));
        await Git(shallow, "fetch", "-q", "--unshallow");
        Assert.True(await RepositoryGit.HoldsAsync(shallow, later, first, CancellationToken.None));
    }

    [Fact]
    public async Task A_default_branch_that_is_gone_is_not_replaced_by_another()
    {
        var first = await NewRepos();
        await Git(Checkout, "branch", "topic");
        await Git(Checkout, "symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/trunk");
        Assert.Equal(("refs/remotes/origin/trunk", true, null), await new GitRefs().MainAsync(Checkout, CancellationToken.None));
        Assert.False(await _main.HasLandedAsync(Checkout, first, CancellationToken.None));
        Assert.Equal(BacklogMain.Everything, (await _main.BranchAsync(Checkout, "topic", CancellationToken.None))!.Paths);
    }

    [Fact]
    public void Kept_answers_stay_within_their_room()
    {
        static ProcessRunner.BoundedResult Answer(int length) => new(new string('x', length), "", 0, false, false);
        var kept = new KeptAnswers(maxChars: 1600);
        kept.Keep("long", Answer(200));
        Assert.Null(kept.Get("long"));
        for (var i = 0; i < 100; i++) kept.Keep("q" + i, Answer(50));
        Assert.NotNull(kept.Get("q99"));
        Assert.InRange(Enumerable.Range(0, 100).Count(i => kept.Get("q" + i) is not null), 1, 1600 / 52);
    }
}
