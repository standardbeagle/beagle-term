using BeagleTerm.SessionServer.Capabilities.AccountOutlook;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.StateSummary;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>Whose plan is written next and how often, and that a plan written by an agent is weighed like any other.</summary>
public sealed class BacklogPlannerTests : IDisposable
{
    private static readonly string Head = new('a', 40);
    private readonly TestTempDir _temp = TestTempDir.Create("backlog-planner");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero));
    private readonly Copies _copies;

    public BacklogPlannerTests() => _copies = new Copies(_temp.Path);
    public void Dispose() => _temp.Dispose();

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private sealed class Copies(string root) : IBacklogWorktrees
    {
        public readonly List<string> Open = [];
        public Task<BacklogWorktree?> CreateAsync(string checkout, string itemId, CancellationToken ct, Func<BacklogWorktree, bool>? record = null, string? at = null)
        {
            var planned = new BacklogWorktree(Path.Combine(root, itemId), "plan/" + itemId, at!, checkout);
            if (record is not null && !record(planned)) throw new BacklogWorktreeNotRecordedException();
            Open.Add(planned.Path);
            return Task.FromResult<BacklogWorktree?>(planned);
        }
        public Task<string> CleanupAsync(BacklogWorktree worktree, CancellationToken ct)
        {
            Open.Remove(worktree.Path);
            return Task.FromResult("removed");
        }
    }

    private sealed class Writer(Func<PlanRequest, PlanAnswer> write) : IPlanWriter
    {
        public readonly List<string> Asked = [];
        public Task<PlanAnswer> WriteAsync(PlanRequest request, string folder, string commit, CancellationToken ct)
        {
            Asked.Add(request.Item.Id);
            return Task.FromResult(write(request));
        }
        public Task<OverviewAnswer> LookOverAsync(OverviewRequest request, string folder, CancellationToken ct) =>
            Task.FromResult(new OverviewAnswer(BacklogOverview.Read("""{"items":[]}""", request)));
    }

    private WorkPlan Plan(params string[] touches) => new() { Revision = 0, Summary = "x", Touches = touches, CheckedCommit = Head, CheckedAt = Now, WrittenBy = "agent", WrittenAt = Now };

    private BacklogService NewService(Writer writer, BacklogStore? store = null) => new(store ?? new BacklogStore(null), _time, 5, plansFirst: true)
    {
        NudgeOnChange = false,
        PlanWriter = writer,
        PlanFolders = _copies,
        ReadMain = (_, _, _) => Task.FromResult(new MainNow(Head, [])),
        ProjectRoot = _ => Path.Combine(_temp.Path, "app"),
        Home = _temp.Path,
    };

    private string Add(BacklogService s, string priority = BacklogPriority.Normal, string prompt = "do it")
    {
        _time.Advance(TimeSpan.FromMilliseconds(1));
        return s.Add(new BacklogService.AddRequest("a", "a", BacklogAgents.Claude, prompt, null, null, priority, null, null, null)).Item!.Id;
    }

    private static readonly AccountShortage Short = new(["alice"], null, null);

    private static async Task Until(Func<bool> done)
    {
        using var hang = TestTimeouts.HangToken();
        while (!done()) await Task.Delay(10, hang.Token);
    }

    [Fact]
    public async Task Nothing_is_planned_unasked_while_the_AI_account_would_run_out()
    {
        var writer = new Writer(r => new(Plan("src/" + r.Item.Id)));
        var s = NewService(writer);
        var (isShort, asked, said) = (true, 0, 0);
        s.AskAccountShort = _ => { asked++; return isShort ? Task.FromResult<AccountShortage?>(Short) : throw new IOException("away"); };
        s.StateChanged += () => said++;
        await s.PlanNextAsync(CancellationToken.None);
        Assert.Equal(0, asked); // nothing to plan, so nobody is asked

        var (one, two) = (Add(s), Add(s));
        Assert.False(await s.PlanNextAsync(CancellationToken.None));
        Assert.True(s.AccountShort);
        Assert.Equal(1, said);

        // What the user asks for is planned all the same, without a look at the account.
        s.AskForPlan(two);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal([two], writer.Asked);
        Assert.Equal(1, asked);

        // One that cannot be asked leaves what it said last; one that has enough again lets planning go on.
        isShort = false;
        Assert.False(await s.PlanNextAsync(CancellationToken.None));
        s.AskAccountShort = _ => Task.FromResult<AccountShortage?>(null);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal([two, one], writer.Asked);
    }

    private BacklogItem AddToPlanNow(BacklogService s, bool held = false, bool unassigned = false)
    {
        _time.Advance(TimeSpan.FromMilliseconds(1));
        return s.Add(new BacklogService.AddRequest("a", "a", BacklogAgents.Claude, "do it", "The task", null, BacklogPriority.Low, null, null, null, Held: held,
            UnassignedHost: unassigned, PlanNow: true, NotifyOnPlan: true)).Item!;
    }

    /// <summary>As the daemon wires them: a change of an item and every look give what is owed.</summary>
    private static BacklogPlanNotices Follow(BacklogService s, PostStore posts)
    {
        var notices = new BacklogPlanNotices(s, posts);
        s.Changed = i => notices.Sync(i.Id);
        return notices;
    }

    [Theory]
    [InlineData("ready", "info", "Planned: The task")]
    [InlineData("questions", "info", "The plan has 2 questions: The task")]
    [InlineData("failed", "warning", "Not planned: The task")]
    public async Task One_added_to_be_planned_at_once_goes_first_and_its_end_is_told_once(string outcome, string severity, string title)
    {
        var (backlog, postsFile) = (Path.Combine(_temp.Path, "backlog.db"), Path.Combine(_temp.Path, "posts.db"));
        var writer = new Writer(r => outcome == "failed" ? new(null, "The planning agent gave no answer")
            : new(Plan("src/" + r.Item.Id) with { Questions = outcome == "questions" ? ["Which?", "When?"] : [] }));
        string id;
        BacklogItem owing;
        {
            var store = new BacklogStore(backlog);
            var (s, posts) = (NewService(writer, store), new PostStore(postsFile, _time));
            Follow(s, posts);
            Add(s, BacklogPriority.Urgent);
            id = AddToPlanNow(s).Id;
            Assert.Empty(posts.List());
            Assert.True(await s.PlanNextAsync(CancellationToken.None));
            Assert.Equal([id], writer.Asked);
            var told = Assert.Single(posts.List());
            Assert.Equal(("a", severity, title, id), (told.ProjectKey, told.Severity, told.Title, told.Work!.ItemId));
            Assert.Equal(outcome == "ready", told.Body!.Contains("It is ready to run.") || told.Body.Contains("not ready to run yet"));
            Assert.False(store.Get(id)!.NotifyOnPlan);
            // The daemon ended after the notice was kept and before the item was.
            owing = store.Get(id)! with { NotifyOnPlan = true };
            store.Put(owing);
        }
        {
            var store = new BacklogStore(backlog);
            var (s, posts) = (NewService(writer, store), new PostStore(postsFile, _time));
            var before = Assert.Single(posts.List());
            Follow(s, posts).SyncAll();
            Assert.Equal(before.PostedAt, Assert.Single(posts.List()).PostedAt);
            Assert.False(store.Get(id)!.NotifyOnPlan);
            // It ended before the notice was kept, too.
            posts.Dismiss([before.Id], null, _ => true, Post.Withdrawn);
            Assert.Empty(posts.List());
            store.Put(owing);
            var notices = Follow(s, posts);
            notices.SyncAll();
            notices.SyncAll();
            Assert.Equal(title, Assert.Single(posts.List()).Title);
        }
    }

    [Fact]
    public async Task One_that_is_held_or_has_no_host_waits_with_its_plan_asked_for()
    {
        var writer = new Writer(r => new(Plan("src/" + r.Item.Id)));
        var s = NewService(writer);
        s.SetPlanSettings(onItsOwn: false);
        var posts = new PostStore(null, _time);
        Follow(s, posts);
        var (held, homeless) = (AddToPlanNow(s, held: true).Id, AddToPlanNow(s, unassigned: true).Id);
        Assert.False(await s.PlanNextAsync(CancellationToken.None));
        Assert.Empty(posts.List());

        s.TakeHere(homeless);
        s.SetHeld(held, held: false);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal([held, homeless], writer.Asked);
        Assert.Equal(2, posts.List().Count);
    }

    [Fact]
    public async Task While_the_AI_account_would_run_out_the_spare_planner_writes_unless_its_own_would_too()
    {
        var (usual, spare) = (new Writer(r => new(Plan("src/" + r.Item.Id))), new Writer(r => new(Plan("src/" + r.Item.Id))));
        var s = NewService(usual);
        s.SparePlanWriter = spare;
        var (isShort, spareShort) = (true, true);
        s.AskAccountShort = _ => Task.FromResult(isShort ? Short : null);
        s.AskSpareShort = _ => Task.FromResult(spareShort ? Short : null);
        var ids = Enumerable.Range(0, 4).Select(_ => Add(s)).ToList();

        Assert.False(await s.PlanNextAsync(CancellationToken.None));
        Assert.True(s.AccountShort);
        s.AskForPlan(ids[3]); // neither has enough, and the user waits: the usual one
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal([ids[3]], usual.Asked);

        spareShort = false;
        s.AskForPlan(ids[2]);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.False(s.AccountShort);
        Assert.Equal([ids[2], ids[0]], spare.Asked);

        isShort = false;
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal([ids[3], ids[1]], usual.Asked);
    }

    [Fact]
    public async Task What_the_user_asked_for_is_written_by_the_usual_planner_when_the_spare_one_cannot_work_here()
    {
        var (usual, spare) = (new Writer(r => new(Plan("src/" + r.Item.Id))), new Writer(_ => new(null, "too old", Begun: false)));
        var s = NewService(usual);
        s.SparePlanWriter = spare;
        s.AskAccountShort = _ => Task.FromResult<AccountShortage?>(Short);
        s.AskSpareShort = _ => Task.FromResult<AccountShortage?>(null);
        var (asked, other) = (Add(s), Add(s));
        s.AskForPlan(asked);

        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal([asked], spare.Asked);
        Assert.Equal([asked], usual.Asked);
        Assert.NotNull(s.Store.Get(asked)!.Plan);

        // Nobody waits for this one: it is not worth the account that is short.
        await s.PlanNextAsync(CancellationToken.None);
        Assert.Equal([asked], usual.Asked);
        Assert.Null(s.Store.Get(other)!.Plan);
    }

    [Fact]
    public async Task Entered_items_are_planned_one_after_the_other_and_become_ready_when_they_fit()
    {
        var n = 0;
        var writer = new Writer(_ => new(Plan("src/" + n++)));
        var s = NewService(writer);
        var (low, urgent) = (Add(s, BacklogPriority.Low), Add(s, BacklogPriority.Urgent));
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.False(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal([urgent, low], writer.Asked);
        Assert.All(s.List(), i => Assert.Equal(BacklogStates.Ready, i.State));
        Assert.Empty(_copies.Open);
        Assert.All(s.List(), i => Assert.Null(i.PlanWorktree));
    }

    [Fact]
    public async Task A_failed_plan_says_why_and_is_tried_a_limited_number_of_times_but_always_when_asked()
    {
        var writer = new Writer(_ => new(null, "The planning agent gave no answer", new PlanUse(1, 2, 3, 4, 5, null)));
        var s = NewService(writer);
        var id = Add(s);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal("The planning agent gave no answer", s.Store.Get(id)!.PlanProblem);
        Assert.False(await s.PlanNextAsync(CancellationToken.None)); // not at once again
        for (var i = 0; i < 10; i++)
        {
            _time.Advance(s.PlanChecks.Apart);
            await s.PlanNextAsync(CancellationToken.None);
        }
        Assert.Equal(s.PlanChecks.AtMost, writer.Asked.Count);
        Assert.Equal((3, 15L), (s.Store.Get(id)!.PlanUse!.Tries, s.Store.Get(id)!.PlanUse!.OutputTokens));

        Assert.Equal(BacklogService.Outcome.Done, s.AskForPlan(id).Outcome);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.False(await s.PlanNextAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_try_that_never_reached_the_planner_does_not_count_and_is_not_repeated_at_once()
    {
        var writer = new Writer(_ => new(Plan("src/a")));
        MainNow main = new(null, [], "The remote can't be reached");
        var s = new BacklogService(new BacklogStore(null), _time, 5, plansFirst: true)
        {
            NudgeOnChange = false, PlanWriter = writer, PlanFolders = _copies, ProjectRoot = _ => _temp.Path,
            ReadMain = (_, _, _) => Task.FromResult(main),
        };
        var id = Add(s);
        for (var i = 0; i < 2 * s.PlanChecks.AtMost; i++)
        {
            Assert.True(await s.PlanNextAsync(CancellationToken.None));
            Assert.Equal("The remote can't be reached", s.Store.Get(id)!.PlanProblem);
            Assert.False(await s.PlanNextAsync(CancellationToken.None));
            _time.Advance(BacklogService.PlanRetry);
        }
        Assert.Empty(writer.Asked);
        main = new(Head, []);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal((BacklogStates.Ready, 1), (s.Store.Get(id)!.State, s.Store.Get(id)!.PlanLooks!.Count));
    }

    [Fact]
    public async Task A_file_to_read_first_is_given_to_the_planner_and_while_it_is_missing_nobody_is_asked()
    {
        string? asked = null;
        var writer = new Writer(r => { asked = ClaudePlanWriter.Question(r); return new(Plan("src/a")); });
        var s = NewService(writer);
        var id = Add(s, prompt: "Read first: ~/COMMON.md.");
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Empty(writer.Asked);
        Assert.Contains("~/COMMON.md", s.Store.Get(id)!.PlanProblem);
        Assert.Null(s.Store.Get(id)!.Plan);
        Assert.Empty(s.Store.Get(id)!.PlanLooks!);

        File.WriteAllText(Path.Combine(_temp.Path, "COMMON.md"), "the shared rules");
        _time.Advance(BacklogService.PlanRetry);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Contains("the shared rules", asked);
        Assert.Equal((BacklogStates.Ready, null), (s.Store.Get(id)!.State, s.Store.Get(id)!.PlanProblem));
    }

    [Fact]
    public void A_file_the_planner_misses_is_why_there_is_no_plan_and_never_a_question()
    {
        var (plan, problem) = ClaudePlanWriter.Read("""{"summary":"s","touches":["src"],"questions":["Paste it?"],"missingFiles":["~/a/BRIEF.md"]}""", Head, Now, "m");
        Assert.Null(plan);
        Assert.Contains("~/a/BRIEF.md", problem);
        Assert.NotNull(ClaudePlanWriter.Read("""{"summary":"s","touches":["src"],"missingFiles":[]}""", Head, Now, "m").Plan);
    }

    [Fact]
    public async Task An_agent_that_was_never_asked_costs_no_try()
    {
        var s = NewService(new Writer(_ => new(null, "too old", Begun: false)));
        var id = Add(s);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal("too old", s.Store.Get(id)!.PlanProblem);
        Assert.Empty(s.Store.Get(id)!.PlanLooks!);
    }

    [Fact]
    public async Task A_session_server_that_is_stopping_begins_no_plan()
    {
        var writer = new Writer(_ => new(Plan("src/a")));
        var s = NewService(writer);
        var id = Add(s);
        s.AskForPlan(id);
        var ends = true;
        s.ServerEnds = () => ends;
        Assert.False(await s.PlanNextAsync(CancellationToken.None));
        Assert.Empty(writer.Asked);
        Assert.NotNull(s.Store.Get(id)!.PlanAskedAt);

        ends = false;
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal([id], writer.Asked);
    }

    [Fact]
    public async Task A_plan_cut_short_by_the_end_of_the_daemon_costs_no_try_and_stays_asked_for()
    {
        using var stop = new CancellationTokenSource();
        var s = NewService(new Writer(_ => { stop.Cancel(); throw new OperationCanceledException(stop.Token); }));
        var id = Add(s);
        s.AskForPlan(id);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.PlanNextAsync(stop.Token));
        Assert.Empty(s.Store.Get(id)!.PlanLooks!);
        Assert.NotNull(s.Store.Get(id)!.PlanAskedAt);
        Assert.False(s.IsPlanning(id));
    }

    [Fact]
    public void The_planner_ignores_the_projects_settings_and_hears_what_the_user_has_not_answered()
    {
        Assert.Contains("--restricted", ClaudeCliStateModel.Arguments("m", "s", bare: false, "Read", "json", restricted: true));
        Assert.DoesNotContain("--restricted", ClaudeCliStateModel.Arguments("m", "s", bare: false));

        var item = new BacklogItem
        {
            Id = "a", Project = "a", ProjectName = "a", Agent = BacklogAgents.Claude, Prompt = "x", Title = "a", Priority = BacklogPriority.Normal, State = BacklogStates.Entered, CreatedAt = Now,
            Plan = Plan("src") with { Questions = ["which one?", "how many?"], DependsOn = ["gone"] }, PlanAnswers = [new PlanReply("how many?", "two", 0), new PlanReply("which one?", "of an older plan", 7)],
        };
        var asked = ClaudePlanWriter.Question(new PlanRequest(item, [], SharedFiles.For([])));
        Assert.Contains("has not answered yet: which one?", asked);
        Assert.DoesNotContain("has not answered yet: how many?", asked);
        Assert.Contains("It waited for these items: gone", asked);
    }

    [Fact]
    public async Task What_is_attached_reaches_the_planner_as_text_or_as_a_picture_that_is_gone_afterwards()
    {
        BacklogFile Attached(string name, string text)
        {
            var path = Path.Combine(_temp.Path, name);
            File.WriteAllText(path, text);
            return new BacklogFile(name, path, text.Length, null);
        }
        string? folder = null;
        var writer = new Writer(r =>
        {
            Assert.Contains(r.Named!.Files, f => f.Text == "the log");
            folder = r.Pictures!.Folder;
            Assert.True(File.Exists(Assert.Single(r.Pictures.Paths)));
            Assert.Contains("attached", ClaudePlanWriter.Question(r));
            return new(Plan("src"));
        });
        var s = NewService(writer);
        var id = s.Add(new BacklogService.AddRequest("a", "a", BacklogAgents.Claude, "", null, null, BacklogPriority.Normal, null, null, null,
            Id: "bl_1a", Files: [Attached("log.txt", "the log"), Attached("shot.png", "png")])).Item!.Id;
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal([id], writer.Asked);
        Assert.NotNull(folder);
        Assert.False(Directory.Exists(folder));
        Assert.NotNull(s.Store.Get(id)!.Plan);
    }

    [Fact]
    public async Task A_claude_that_cannot_be_restricted_plans_nothing()
    {
        // Prints its arguments and knows no such switch: nothing of the project may reach it.
        var cli = OperatingSystem.IsWindows() ? ("cmd.exe", new[] { "/c", "echo" }) : ("echo", []);
        var writer = new ClaudePlanWriter(new ClaudeCliStateModel(cli.Item1, "m", () => null, leading: cli.Item2));
        var item = new BacklogItem { Id = "a", Project = "a", ProjectName = "a", Agent = BacklogAgents.Claude, Prompt = "x", Title = "a", Priority = BacklogPriority.Normal, State = BacklogStates.Entered, CreatedAt = Now };
        var answer = await writer.WriteAsync(new PlanRequest(item, [], SharedFiles.For([])), _temp.Path, Head, CancellationToken.None);
        Assert.Null(answer.Plan);
        Assert.Contains("update it", answer.Problem);
        Assert.False(answer.Begun);
    }

    /// <summary>The planner is an agent too: it runs on the account picked for agents, and with none it is not begun, so no try is spent.</summary>
    [SkippableFact]
    public async Task The_planner_runs_on_the_account_picked_for_agents_or_not_at_all()
    {
        Skip.If(OperatingSystem.IsWindows(), "a shell script stands in for claude");
        var cli = Path.Combine(_temp.Path, "claude.sh");
        File.WriteAllText(cli, "case \"$*\" in *--help*) echo '--restricted';; *) cat >/dev/null; echo \"${CLAUDE_CONFIG_DIR-none}\" >> \"$0.log\"; echo '{}';; esac\n");
        var says = """{"accounts":[{"id":"a"}],"pick":"a","launch":"/home/dev/.claude-accounts/ai"}""";
        var accounts = new BeagleTerm.SessionServer.Capabilities.AiUsage.ClaudeAgentAccounts(new(_ => "/x/ai-usage",
            (_, _) => Task.FromResult<BeagleTerm.SessionServer.Capabilities.HostToolOutput?>(new(says, 0))));
        var writer = new ClaudePlanWriter(new ClaudeCliStateModel("/bin/sh", "m", () => null, leading: [cli]), accounts: accounts);
        var item = new BacklogItem { Id = "a", Project = "a", ProjectName = "a", Agent = BacklogAgents.Claude, Prompt = "x", Title = "a", Priority = BacklogPriority.Normal, State = BacklogStates.Entered, CreatedAt = Now };
        Task<PlanAnswer> Write() => writer.WriteAsync(new PlanRequest(item, [], SharedFiles.For([])), _temp.Path, Head, CancellationToken.None);
        Assert.True((await Write()).Begun);
        Assert.Equal(["/home/dev/.claude-accounts/ai"], File.ReadAllLines(cli + ".log"));

        says = """{"accounts":[{"id":"a"}],"why":"alice: 86% used"}""";
        var answer = await Write();
        Assert.Equal((null, false), (answer.Plan, answer.Begun));
        Assert.Contains("alice: 86% used", answer.Problem);
        Assert.Single(File.ReadAllLines(cli + ".log"));
    }

    [Fact]
    public async Task A_ready_item_planned_again_waits_for_the_new_plan_and_keeps_the_old_one_when_there_is_none()
    {
        PlanAnswer next = new(Plan("src/a"));
        var s = NewService(new Writer(_ => next));
        var id = Add(s);
        await s.PlanNextAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Ready, s.Store.Get(id)!.State);

        next = new(null, "The planning agent gave no answer");
        Assert.Equal(BacklogStates.Entered, s.AskForPlan(id).Item!.State);
        Assert.Equal(NotReady.PlannedAgain, s.NotReadyBecause(s.Store.Get(id)!)!.Why);
        s.Settle();
        Assert.Equal(BacklogStates.Entered, s.Store.Get(id)!.State);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal((BacklogStates.Ready, 1), (s.Store.Get(id)!.State, s.Store.Get(id)!.PlanRevision));

        next = new(Plan("src/b"));
        s.SetHeld(id, true);
        Assert.False(await s.PlanNextAsync(CancellationToken.None)); // nobody plans what is held back
        s.AskForPlan(id);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal((BacklogStates.Ready, 2), (s.Store.Get(id)!.State, s.Store.Get(id)!.PlanRevision));
    }

    /// <summary>x, an item that depends on it, and one that depends on that.</summary>
    private (string X, string Direct, string Second) AddChain(BacklogService s)
    {
        string Planned(string path, params string[] needs)
        {
            var id = Add(s, prompt: path);
            Assert.Null(s.SetPlan(id, Plan(path) with { DependsOn = needs }, 0).Problem);
            return id;
        }
        var x = Planned("x");
        var direct = Planned("direct", x);
        return (x, direct, Planned("second", direct));
    }

    [Fact]
    public async Task What_depends_on_an_item_that_is_put_back_is_planned_once_more_each_time_and_may_keep_that()
    {
        PlanRequest? request = null;
        string[] needs = [];
        var writer = new Writer(r => { request = r; return new(Plan("direct") with { DependsOn = needs }); });
        var store = new BacklogStore(null);
        var s = NewService(writer, store);
        var (x, direct, second) = AddChain(s);
        needs = [x];
        Assert.False(await s.PlanNextAsync(CancellationToken.None));

        s.SetHeld(x, true);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        var asked = ClaudePlanWriter.Question(request!);
        Assert.Contains($"The user put these items back, so their work may never come: {x}.", asked);
        Assert.Contains($"{x}, put back, ", asked);

        // It keeps the dependency: nobody is asked again, by the next daemon either. What depends on it in turn is not asked at all.
        Assert.Equal(new ReadyVerdict(NotReady.WaitsFor, x), s.NotReadyBecause(s.Store.Get(direct)!));
        s.Settle();
        Assert.False(await s.PlanNextAsync(CancellationToken.None));
        s = NewService(writer, store);
        s.Settle();
        Assert.False(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal([direct], writer.Asked);
        Assert.Equal([x], s.PutBackWaitOf(s.Store.Get(direct)!).Before);
        Assert.Equal([x], s.PutBackWaitOf(s.Store.Get(second)!).Before);
        Assert.Equal(2, s.PutBackWaitOf(s.Store.Get(x)!).Behind);

        s.SetHeld(x, false);
        Assert.Empty(s.PutBackWaitOf(s.Store.Get(second)!).Before);
        Assert.False(await s.PlanNextAsync(CancellationToken.None));

        // Put back another time, and now it does without.
        _time.Advance(TimeSpan.FromMinutes(1));
        needs = [];
        s.SetHeld(x, true);
        Assert.False(await s.PlanNextAsync(CancellationToken.None)); // a plan is looked at so often and no more
        _time.Advance(PlanChecks.Default.Apart);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal([direct, direct], writer.Asked);
        Assert.Equal((BacklogStates.Ready, 0), (s.Store.Get(direct)!.State, s.PutBackWaitOf(s.Store.Get(x)!).Behind));
        Assert.Empty(s.PutBackWaitOf(s.Store.Get(second)!).Before);
    }

    [Fact]
    public async Task A_plan_begun_before_the_item_was_put_back_is_written_once_more_and_a_failed_try_is_not()
    {
        BacklogService s = null!;
        string x = "";
        var tries = 0;
        var writer = new Writer(_ =>
        {
            if (++tries == 1) s.SetHeld(x, true);
            return tries == 1 ? new(Plan("direct") with { DependsOn = [x] }) : new(null, "The planning agent gave no answer");
        });
        s = NewService(writer);
        (x, var direct, _) = AddChain(s);
        s.AskForPlan(direct);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        _time.Advance(PlanChecks.Default.Apart);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        _time.Advance(PlanChecks.Default.Apart);
        Assert.False(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal((2, "The planning agent gave no answer"), (tries, s.Store.Get(direct)!.PlanProblem));
        Assert.Equal([x], s.PutBackWaitOf(s.Store.Get(direct)!).Before);
    }

    [Fact]
    public async Task A_try_that_reached_no_planner_told_nobody_and_is_made_again()
    {
        var tries = 0;
        var s = NewService(new Writer(_ => ++tries == 1 ? new(null, "no account", Begun: false) : new(Plan("direct"))));
        var (x, direct, _) = AddChain(s);
        s.SetHeld(x, true);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.False(await s.PlanNextAsync(CancellationToken.None)); // not at once
        _time.Advance(BacklogService.PlanRetry);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal((2, BacklogStates.Ready), (tries, s.Store.Get(direct)!.State));
    }

    [Fact]
    public async Task Planning_around_a_put_back_item_keeps_to_the_limits_of_planning_nobody_asked_for()
    {
        var writer = new Writer(_ => new(Plan("direct")));
        var s = NewService(writer);
        var (x, direct, _) = AddChain(s);
        s.SetHeld(x, true);
        s.SetPlanSettings(false);
        Assert.False(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal([x], s.PutBackWaitOf(s.Store.Get(direct)!).Before);
        s.SetPlanSettings(true);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal([direct], writer.Asked);
    }

    [Fact]
    public async Task A_question_for_the_user_is_not_taken_away_and_a_move_puts_nothing_back()
    {
        var writer = new Writer(_ => throw new InvalidOperationException("nobody is to be asked"));
        var s = NewService(writer);
        var (x, direct, _) = AddChain(s);
        s.SetPlan(direct, Plan("direct") with { DependsOn = [x], Questions = ["which?"] }, 1);
        s.SetHeld(x, true);
        Assert.Equal(NotReady.Question, s.NotReadyBecause(s.Store.Get(direct)!)!.Why);
        Assert.True(s.AsksUser(s.Store.Get(direct)!));
        Assert.Equal([x], s.PutBackWaitOf(s.Store.Get(direct)!).Before);

        // Held for a move to another host, it is on its way and not put back.
        s.Store.Put(s.Store.Get(x)! with { Move = new BacklogMove("m", null, false, null, 1, At: Now) });
        s.SetPlan(direct, Plan("direct") with { DependsOn = [x] }, 2);
        Assert.Empty(s.PutBackWaitOf(s.Store.Get(direct)!).Before);
        Assert.False(await s.PlanNextAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_plan_the_rule_cannot_use_is_refused_and_the_item_stays_entered()
    {
        var s = NewService(new Writer(_ => new(Plan("../elsewhere"))));
        var id = Add(s);
        await s.PlanNextAsync(CancellationToken.None);
        var item = s.Store.Get(id)!;
        Assert.Equal((BacklogStates.Entered, null), (item.State, item.Plan));
        Assert.Contains("not a path in the repository", item.PlanProblem);
    }

    [Fact]
    public async Task An_item_removed_while_it_is_planned_leaves_no_copy_behind_and_a_killed_daemons_copy_is_removed()
    {
        BacklogService? s = null;
        s = NewService(new Writer(r => { s!.Remove(r.Item.Id); return new(Plan("src/x")); }));
        Add(s);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Empty(s.List());
        Assert.Empty(_copies.Open);

        var store = new BacklogStore(Path.Combine(_temp.Path, "backlog.db"));
        var before = NewService(new Writer(_ => new(null, "x")), store);
        var id = Add(before);
        var left = new BacklogWorktree(Path.Combine(_temp.Path, "left"), "plan/left", Head, _temp.Path);
        _copies.Open.Add(left.Path);
        store.Put(store.Get(id)! with { PlanWorktree = left });
        before.NudgeOnChange = true;
        before.AskForPlan(id); // looks at everything, on the pool
        await Until(() => store.Get(id)!.PlanProblem is not null && _copies.Open.Count == 0);
    }

    [Fact]
    public void The_next_to_start_are_planned_while_there_is_room_and_the_account_lasts_and_urgent_ones_go_first()
    {
        BacklogItem Item(string id, string state = BacklogStates.Entered, string priority = BacklogPriority.Normal) => new()
        {
            Id = id, Project = "a", ProjectName = "a", Agent = BacklogAgents.Claude, Prompt = "x", Title = id, Priority = priority, State = state, CreatedAt = Now,
        };
        string? Next(IReadOnlyList<BacklogItem> items, bool onItsOwn = true, bool accountShort = false, bool room = true, string why = NotReady.NoPlan, int places = 0, string[]? planning = null, string? failed = null) =>
            PlanTurn.Next(items, _ => new ReadyVerdict(why), i => i.Plan is { ChangedSince.Count: > 0 }, BacklogPause.None, PlanSettings.Default with { OnItsOwn = onItsOwn }, PlanChecks.Default, accountShort, room, places, i => planning?.Contains(i.Id) == true, i => i.Id != failed, Now)?.Id;

        var normal = Item("normal");
        var urgent = Item("urgent", priority: BacklogPriority.Urgent);
        var asked = Item("asked", priority: BacklogPriority.Low) with { PlanAskedAt = Now };
        Assert.Equal("asked", Next([normal, urgent, asked]));
        Assert.Equal("urgent", Next([normal, urgent]));

        // Not more than the next few: two ahead of the free places, those being planned included.
        BacklogItem[] Before(int n, string state = BacklogStates.Ready) =>
            [.. Enumerable.Range(0, n).Select(k => Item("a" + k, state) with { Plan = state == BacklogStates.Ready ? null : Plan("src/a" + k) })];
        Assert.Equal("normal", Next([normal, .. Before(1)]));
        Assert.Null(Next([normal, .. Before(2)]));
        Assert.Null(Next([normal, .. Before(1), Item("a8")], planning: ["a8"]));
        Assert.Equal("normal", Next([normal, .. Before(1), Item("z8"), Item("z9")], planning: ["z8", "z9"])); // both behind it
        // One the planner could not be asked about is ready all the same, so it counts, and is not tried again at once.
        Assert.Null(Next([normal, .. Before(2)], failed: "a0"));
        Assert.Null(Next([normal], failed: "normal"));
        // One with an out-of-date plan keeps its files from the others until it is looked at, so it is looked at wherever it is in line.
        Assert.Equal("normal", Next([normal, .. Before(9)], why: NotReady.CodeChanged));
        Assert.Equal("normal", Next([normal, .. Before(2)], places: 1));
        Assert.Equal("urgent", Next([urgent, .. Before(9)]));
        // Projects take turns, so one with many ready items doesn't keep another's from being planned.
        Assert.Equal("other", Next([normal, Item("other") with { Project = "b" }, .. Before(9)]));
        // Those behind it in line, and those that can't start for now, don't keep it from being planned.
        Assert.Equal("normal", Next([normal, .. Before(9).Select(i => i with { Priority = BacklogPriority.Low })]));
        Assert.Equal("normal", Next([normal, .. Before(9).Select(i => i with { NotBefore = Now.AddMinutes(1) })]));
        // Those with a plan that wait for another item count while no place is free, but only beside one that can start: a project with nothing
        // that could would be passed by the others for ever.
        BacklogItem[] waiting = [.. Before(2, BacklogStates.Entered)];
        string? Behind(int places, params BacklogItem[] more) => PlanTurn.Next([normal, .. waiting, .. more], i => new ReadyVerdict(i.Plan is null ? NotReady.NoPlan : NotReady.Overlaps), i => i.Plan is { ChangedSince.Count: > 0 }, BacklogPause.None,
            PlanSettings.Default, PlanChecks.Default, false, true, places, _ => false, _ => true, Now)?.Id;
        Assert.Equal("normal", Behind(0));
        Assert.Null(Behind(0, Item("a8", BacklogStates.Ready)));
        Assert.Equal("normal", Behind(1, Item("a8", BacklogStates.Ready)));

        // An urgent item whose plan is out of date is looked at when only ready ones are in its way: they give way to it.
        var changed = urgent with { Plan = Plan("src") with { ChangedSince = ["src/x"] } };
        string? Changed(string why, string other, string priority = BacklogPriority.Normal, DateTime? asked = null) => PlanTurn.Next([changed, Item("other", other, priority) with { StartAskedAt = asked }], i => new ReadyVerdict(i.Id == "urgent" ? why : NotReady.Held, "other"),
            i => i.Plan is { ChangedSince.Count: > 0 }, BacklogPause.None, PlanSettings.Default, PlanChecks.Default, false, true, 0, _ => false, _ => true, Now)?.Id;
        Assert.Equal("urgent", Changed(NotReady.Overlaps, BacklogStates.Ready));
        Assert.Null(Changed(NotReady.Overlaps, BacklogStates.Running));
        Assert.Null(Changed(NotReady.Overlaps, BacklogStates.Ready, BacklogPriority.Urgent));
        Assert.Null(Changed(NotReady.Overlaps, BacklogStates.Ready, asked: Now));
        Assert.Null(Changed(NotReady.WaitsFor, BacklogStates.Ready));
        Assert.Null(Next([normal], room: false));
        Assert.Equal("urgent", Next([normal, urgent], room: false));
        Assert.Null(Next([normal, urgent], accountShort: true));
        Assert.Null(Next([normal, urgent], onItsOwn: false));
        Assert.Equal("asked", Next([normal, asked], onItsOwn: false, accountShort: true, room: false, why: NotReady.Question));
        Assert.Null(Next([normal, urgent], why: NotReady.Question));
        Assert.Null(Next([normal, urgent], why: NotReady.Overlaps));
        Assert.Equal("urgent", Next([normal, urgent], why: NotReady.NeedsMissing));
        // What the overview says it needs first keeps an item from being planned, but not an urgent one.
        Assert.Null(Next([normal], why: NotReady.WaitsFor));
        Assert.Equal("urgent", Next([normal, urgent], why: NotReady.WaitsFor));
        Assert.Null(Next([urgent with { Plan = Plan("src") }], why: NotReady.WaitsFor));
        Assert.Null(Next([normal with { PlanLooks = [Now] }]));
    }

    [Fact]
    public async Task While_a_plan_is_looked_at_again_the_next_item_leaves_the_files_to_it_and_where_nobody_will_look_it_starts()
    {
        BacklogService? s = null;
        string? first = null, second = null;
        string[] both = ["src/a.cs", "src/b.cs", "src/c.cs", "src/d.cs"];
        var seen = 0;
        s = NewService(new Writer(r =>
        {
            if (r.Item.Plan is null) return new(Plan([r.Item.Id == first ? "src/one" : "src/two", .. both]));
            // The look goes on, and whatever happens elsewhere has everything weighed.
            s!.Settle();
            Assert.Equal((BacklogStates.Entered, BacklogStates.Entered), (s.Store.Get(first!)!.State, s.Store.Get(second!)!.State));
            Assert.Contains("src/one/x.cs", r.Item.Plan.ChangedSince);
            seen++;
            return new(Plan(["src/one", .. both]));
        }));
        (first, second) = (Add(s), Add(s));
        await s.PlanNextAsync(CancellationToken.None);
        await s.PlanNextAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Ready, BacklogStates.Entered), (s.Store.Get(first)!.State, s.Store.Get(second)!.State));

        _time.Advance(s.PlanChecks.Apart);
        s.MainMoved("a", new string('b', 40), _ => ["src/one/x.cs"]);
        Assert.Equal(NotReady.CodeChanged, s.NotReadyBecause(s.Store.Get(first)!)!.Why);
        Assert.Equal(new ReadyVerdict(NotReady.Overlaps, first, CommonFiles: 4), s.NotReadyBecause(s.Store.Get(second)!));
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal((1, BacklogStates.Ready, BacklogStates.Entered), (seen, s.Store.Get(first)!.State, s.Store.Get(second)!.State));

        _time.Advance(s.PlanChecks.Apart);
        s.MainMoved("a", new string('c', 40), _ => ["src/one/x.cs"]);
        Assert.Equal((BacklogStates.Entered, BacklogStates.Entered), (s.Store.Get(first)!.State, s.Store.Get(second)!.State));
        s.SetPlanSettings(onItsOwn: false);
        Assert.Equal((BacklogStates.Ready, BacklogStates.Entered), (s.Store.Get(first)!.State, s.Store.Get(second)!.State));
        s.SetPlanSettings(onItsOwn: true);
        Assert.Equal((BacklogStates.Entered, BacklogStates.Entered), (s.Store.Get(first)!.State, s.Store.Get(second)!.State));
        s.AskAccountShort = _ => Task.FromResult<AccountShortage?>(Short);
        Assert.False(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal((BacklogStates.Ready, BacklogStates.Entered), (s.Store.Get(first)!.State, s.Store.Get(second)!.State));
        // Whoever asks for the look does not give the files away with it.
        s.AskForPlan(first);
        Assert.Equal((BacklogStates.Entered, BacklogStates.Entered), (s.Store.Get(first)!.State, s.Store.Get(second)!.State));
    }

    [Fact]
    public async Task A_ready_item_with_an_old_plan_is_looked_at_once_the_AI_account_has_enough_again()
    {
        var writer = new Writer(_ => new(Plan("src/a")));
        var s = NewService(writer);
        var id = Add(s);
        await s.PlanNextAsync(CancellationToken.None);
        _time.Advance(s.PlanChecks.Apart);
        s.MainMoved("a", new string('b', 40), _ => ["src/a/x.cs"]);
        s.AskAccountShort = _ => Task.FromResult<AccountShortage?>(Short);
        Assert.False(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal(BacklogStates.Ready, s.Store.Get(id)!.State);
        s.AskAccountShort = _ => Task.FromResult<AccountShortage?>(null);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal([id, id], writer.Asked);
    }

    [Fact]
    public async Task The_planner_is_not_told_of_a_shared_file_that_changed()
    {
        var told = new List<string>();
        var s = NewService(new Writer(r =>
        {
            told.AddRange(r.Item.Plan?.ChangedSince ?? []);
            return new(Plan("src/a", "docs/DESIGN.md"));
        }));
        var id = Add(s);
        await s.PlanNextAsync(CancellationToken.None);
        _time.Advance(s.PlanChecks.Apart);
        s.MainMoved("a", new string('b', 40), _ => ["src/a/x.cs", "docs/DESIGN.md"]);
        s.SetPlanSettings(null, "a", [new SharedPath("docs/DESIGN.md", "Keep both changes.")]);
        s.ReadMain = (_, _, _) => Task.FromResult(new MainNow(new string('b', 40), ["src/a/x.cs", "docs/DESIGN.md"]));
        Assert.Equal(NotReady.CodeChanged, s.NotReadyBecause(s.Store.Get(id)!)?.Why);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal(["src/a/x.cs"], told);
    }

    [Fact]
    public async Task An_item_that_starts_while_main_is_compared_keeps_the_commit_it_was_taken_with()
    {
        var s = NewService(new Writer(_ => new(Plan("src/a"))));
        var id = Add(s);
        await s.PlanNextAsync(CancellationToken.None);
        s.MainMoved("a", new string('b', 40), _ =>
        {
            s.Store.Put(s.Store.Get(id)! with { State = BacklogStates.Starting });
            return ["src/a/x.cs"];
        });
        Assert.Empty(s.Store.Get(id)!.Plan!.ChangedSince);
    }

    [Fact]
    public async Task A_look_that_gives_no_plan_does_not_keep_the_item_waiting()
    {
        PlanAnswer next = new(Plan("src/a"));
        var writer = new Writer(_ => next);
        var s = NewService(writer);
        var id = Add(s);
        await s.PlanNextAsync(CancellationToken.None);
        // Too soon after the plan for another look: it stays ready, and its plan says what changed.
        s.MainMoved("a", new string('b', 40), _ => ["src/a/x.cs"]);
        Assert.Equal(BacklogStates.Ready, s.Store.Get(id)!.State);
        Assert.Equal(["src/a/x.cs"], s.Store.Get(id)!.Plan!.ChangedSince);

        _time.Advance(s.PlanChecks.Apart);
        s.Settle();
        Assert.Equal(NotReady.CodeChanged, s.NotReadyBecause(s.Store.Get(id)!)?.Why);
        next = new(null, "The planning agent gave no answer");
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal(2, writer.Asked.Count);
        Assert.Equal((BacklogStates.Ready, 1), (s.Store.Get(id)!.State, s.Store.Get(id)!.Plan!.ChangedSince.Count));
    }

    [Fact]
    public async Task An_urgent_item_whose_plan_is_out_of_date_is_looked_at_though_a_ready_one_has_its_files()
    {
        var s = NewService(new Writer(_ => new(Plan("src/a/w.cs", "src/a/x.cs", "src/a/y.cs", "src/a/z.cs"))));
        var urgent = Add(s, BacklogPriority.Urgent);
        await s.PlanNextAsync(CancellationToken.None);
        _time.Advance(s.PlanChecks.Apart);
        s.SetHeld(urgent, true);
        var normal = Add(s);
        await s.PlanNextAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Ready, s.Store.Get(normal)!.State);
        s.Store.Put(s.Store.Get(urgent)! with { Plan = s.Store.Get(urgent)!.Plan! with { ChangedSince = ["src/a/x.cs"] } });
        s.SetHeld(urgent, false);
        Assert.Equal((BacklogStates.Entered, BacklogStates.Ready), (s.Store.Get(urgent)!.State, s.Store.Get(normal)!.State));
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal((BacklogStates.Ready, BacklogStates.Entered), (s.Store.Get(urgent)!.State, s.Store.Get(normal)!.State));
    }

    [Fact]
    public async Task An_answered_question_is_planned_again_with_the_answer_and_a_plan_written_without_it_is_not_taken()
    {
        BacklogService? s = null;
        var id = "";
        var round = 0;
        var writer = new Writer(r =>
        {
            round++;
            if (round == 1) return new(Plan("src/x") with { Questions = ["which?"] });
            if (round == 2) s!.AnswerPlan(id, s.Store.Get(id)!.PlanRevision, [new PlanReply("which?", "that one")]); // while it is written
            return new(Plan("src/" + (r.Item.PlanAnswers?[^1].Answer ?? "none")));
        });
        s = NewService(writer);
        id = Add(s);
        await s.PlanNextAsync(CancellationToken.None);
        Assert.Equal(NotReady.Question, s.NotReadyBecause(s.Store.Get(id)!)!.Why);
        Assert.Equal(BacklogService.Outcome.Changed, s.AnswerPlan(id, 7, [new PlanReply("which?", "x")]).Outcome);
        Assert.Equal(BacklogService.Outcome.Done, s.AnswerPlan(id, 1, [new PlanReply("which?", "this one")]).Outcome);
        await s.PlanNextAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Entered, s.Store.Get(id)!.State);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal(BacklogStates.Ready, s.Store.Get(id)!.State);
        Assert.Equal(["src/that one"], s.Store.Get(id)!.Plan!.Touches);
    }

    [Fact]
    public async Task A_try_that_failed_after_the_answer_is_made_again()
    {
        PlanAnswer next = new(Plan("src/x") with { Questions = ["which?"] });
        var writer = new Writer(_ => next);
        var s = NewService(writer);
        var id = Add(s);
        await s.PlanNextAsync(CancellationToken.None);
        s.AnswerPlan(id, 1, [new PlanReply("which?", "this one")]);
        next = new(null, "The planning agent gave no answer");
        await s.PlanNextAsync(CancellationToken.None);
        Assert.Equal("The planning agent gave no answer", s.Store.Get(id)!.PlanProblem);
        next = new(Plan("src/x"));
        for (var i = 0; i < 5 && s.Store.Get(id)!.State != BacklogStates.Ready; i++)
        {
            _time.Advance(s.PlanChecks.Apart);
            await s.PlanNextAsync(CancellationToken.None);
        }
        Assert.Equal((BacklogStates.Ready, 3), (s.Store.Get(id)!.State, writer.Asked.Count));
    }

    [Fact]
    public void A_question_may_come_with_options_a_recommendation_and_why()
    {
        var (plan, _) = ClaudePlanWriter.Read("""{"summary":"s","touches":["a"],"questions":["plain?",{"question":"Which?","options":[{"label":"A","detail":"first"},"B"],"recommended":"A","why":"simpler"},{"question":"Bare?","options":[],"recommended":null}]}""", Head, Now, "m");
        Assert.Equal(["plain?", "Which?", "Bare?"], plan!.Questions);
        var choices = Assert.Single(plan.Choices!);
        Assert.Equal(("Which?", "A", "simpler"), (choices.Question, choices.Recommended, choices.Why));
        Assert.Equal([new PlanOption("A", "first"), new PlanOption("B")], choices.Options);
        Assert.Null(ClaudePlanWriter.Read("""{"summary":"s","touches":["a"],"questions":[7]}""", Head, Now, "m").Plan);
    }

    [Fact]
    public void What_the_cli_answers_says_what_the_plan_used()
    {
        var (text, use) = ClaudePlanWriter.Opened("{\"is_error\":false,\"result\":\"hi\",\"duration_ms\":1500,\"total_cost_usd\":0.25,\"usage\":{\"input_tokens\":1,\"cache_creation_input_tokens\":2,\"cache_read_input_tokens\":4,\"output_tokens\":8}}");
        Assert.Equal(("hi", new PlanUse(1, 1.5, 3, 4, 8, 0.25)), (text, use));
        Assert.Null(ClaudePlanWriter.Opened("{\"is_error\":true,\"result\":\"no\"}").Text);
        Assert.Equal((null, null), ClaudePlanWriter.Opened("{\"result\":\"cut"));
    }

    [Fact]
    public void An_answer_is_read_even_with_words_around_it_and_anything_else_is_no_plan()
    {
        var (plan, _) = ClaudePlanWriter.Read("Here: {\"summary\":\"s\",\"touches\":[\"a/b.cs\"],\"needs\":{\"cores\":4,\"memMb\":null,\"kind\":\"windows\"},\"questions\":[\"which?\"]} done", Head, Now, "m");
        Assert.Equal(["a/b.cs"], plan!.Touches);
        Assert.Equal(new WorkNeeds(4, null, "windows"), plan.Needs);
        Assert.Equal(["which?"], plan.Questions);
        foreach (var bad in new[] { "", "no", "{", "{\"touches\":[1]}", "[]" })
            Assert.Null(ClaudePlanWriter.Read(bad, Head, Now, "m").Plan);
    }
}
