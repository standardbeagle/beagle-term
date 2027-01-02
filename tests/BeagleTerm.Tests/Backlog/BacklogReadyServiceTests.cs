using BeagleTerm.SessionServer.Capabilities.AccountOutlook;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// Entered and Ready to run in the service (docs/design/backlog/READY.md): what may start, and what is asked again in the step that
/// starts it. The rule itself is <see cref="BacklogReadinessTests"/>.
/// </summary>
public sealed class BacklogReadyServiceTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("backlog-ready");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero));
    private readonly HashSet<string> _live = [];
    private readonly List<string> _started = [];
    private readonly Worktrees _worktrees;

    private static string Commit(char c) => new(c, 40);

    public BacklogReadyServiceTests() => _worktrees = new Worktrees(_temp.Path);
    public void Dispose() => _temp.Dispose();

    private sealed class Worktrees(string root) : IBacklogWorktrees
    {
        public readonly Dictionary<string, string?> At = [];
        public Action? Making;

        public Task<BacklogWorktree?> CreateAsync(string checkout, string itemId, CancellationToken ct, Func<BacklogWorktree, bool>? record = null, string? at = null)
        {
            Making?.Invoke();
            var planned = new BacklogWorktree(Path.Combine(root, "worktrees", itemId), "bl/" + itemId, at ?? "head", checkout);
            if (record is not null && !record(planned)) throw new BacklogWorktreeNotRecordedException();
            Directory.CreateDirectory(Path.Combine(planned.Path, ".git"));
            At[itemId] = at;
            return Task.FromResult<BacklogWorktree?>(planned);
        }

        public Task<string> CleanupAsync(BacklogWorktree worktree, CancellationToken ct) => Task.FromResult("removed");
    }

    private BacklogService NewService(BacklogStore? store = null, bool plansFirst = true, int? maxRunning = 5) => new(store ?? new BacklogStore(null), _time, maxRunning, plansFirst)
    {
        NudgeOnChange = false,
        InstanceId = "daemon-1",
        IsLive = _live.Contains,
        Worktrees = _worktrees,
        ProjectRoot = project =>
        {
            var dir = Path.Combine(_temp.Path, "checkouts", project);
            Directory.CreateDirectory(Path.Combine(dir, ".git"));
            return dir;
        },
        Start = (item, _, _, _) =>
        {
            _started.Add(item.Id);
            _live.Add("p-" + item.Id);
            return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
        },
    };

    private string Add(BacklogService s, string project = "a", string priority = BacklogPriority.Normal, string agent = BacklogAgents.Claude)
    {
        _time.Advance(TimeSpan.FromMilliseconds(1));
        return s.Add(new BacklogService.AddRequest(project, project, agent, "do it", null, null, priority, null, null, null)).Item!.Id;
    }

    private WorkPlan Plan(params string[] touches) => new() { Summary = "change it", Touches = touches, CheckedCommit = Commit('a'), CheckedAt = _time.GetUtcNow().UtcDateTime, Revision = 0, WrittenBy = "agent", WrittenAt = _time.GetUtcNow().UtcDateTime };

    /// <summary>More of a folder's files than two items may both change.</summary>
    private static string[] Files(string folder) => [.. Enumerable.Range(0, BacklogReadiness.MaxCommonFiles + 1).Select(i => $"{folder}/{i}.cs")];

    private static void Give(BacklogService s, string id, WorkPlan plan, int revision = 0)
    {
        var (outcome, _, problem) = s.SetPlan(id, plan, revision);
        Assert.Null(problem);
        Assert.Equal(BacklogService.Outcome.Done, outcome);
    }

    private static string State(BacklogService s, string id) => s.Store.Get(id)!.State;
    private static string? Why(BacklogService s, string id) => s.NotReadyBecause(s.Store.Get(id)!)?.Why;

    [Fact]
    public async Task Plans_switched_on_while_it_runs_hold_what_waits_and_leave_what_runs()
    {
        var s = NewService(plansFirst: false, maxRunning: 1);
        var (running, waiting) = (Add(s), Add(s));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Running, BacklogStates.Queued), (State(s, running), State(s, waiting)));

        s.Configure(new BacklogSettings(PlansFirst: true, MaxRunning: 2));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Running, BacklogStates.Entered), (State(s, running), State(s, waiting)));
        Assert.Equal([running], _started);

        s.Configure(new BacklogSettings(PlansFirst: false, MaxRunning: 2));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([running, waiting], _started);
    }

    [Fact]
    public async Task A_lower_limit_ends_nobody_and_starts_nobody_until_there_is_room()
    {
        var s = NewService(plansFirst: false, maxRunning: 2);
        var (one, two, three) = (Add(s), Add(s), Add(s));
        await s.TickAsync(CancellationToken.None);
        s.Configure(new BacklogSettings(false, 1));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Running, BacklogStates.Running, BacklogStates.Queued), (State(s, one), State(s, two), State(s, three)));
        s.Configure(new BacklogSettings(false, 3));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([one, two, three], _started);
    }

    [Fact]
    public async Task The_user_starts_one_ready_item_over_the_limit_and_an_agent_does_not()
    {
        var s = NewService(maxRunning: 1);
        var (busy, wanted, clash, next) = (Add(s), Add(s), Add(s), Add(s));
        Give(s, busy, Plan("src/busy"));
        await s.TickAsync(CancellationToken.None);
        Give(s, wanted, Plan("src/wanted"));
        Give(s, clash, Plan(Files("src/busy")));
        Give(s, next, Plan("src/next"));

        Assert.Equal(BacklogService.Outcome.Done, s.StartNext(wanted, 1).Outcome);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([busy], _started);

        // It needs the files of the one that runs: the user's word does not change that.
        Assert.Equal(BacklogService.Outcome.NotReady, s.StartNext(clash, 1, byUser: true).Outcome);
        Assert.Equal(BacklogService.Outcome.Done, s.StartNext(wanted, 1, byUser: true).Outcome);
        await s.TickAsync(CancellationToken.None);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([busy, wanted], _started);
        Assert.Equal((BacklogStates.Ready, 2), (State(s, next), s.RunningCount));

        // Two run where one may: the next one waits for both.
        s.OnExited("p-" + busy, 0);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([busy, wanted], _started);
    }

    private static readonly AccountShortage Short = new(["alice"], null, null);

    private BacklogService WithoutALimit(IBacklogCapacity? room, Func<string, bool>? isShort = null)
    {
        var s = NewService(maxRunning: null);
        s.Capacity = room;
        if (isShort is not null) s.AskShortage = (agent, _) => Task.FromResult(isShort(agent) ? Short : null);
        return s;
    }

    [Fact]
    public async Task Without_a_set_limit_the_machine_decides_up_to_a_ceiling()
    {
        var room = new NoRoomAtFirst { HasRoom = true };
        var s = WithoutALimit(room);
        Assert.Equal((false, BacklogService.SafetyCeiling), (s.IsLimitSet, s.MaxRunning));
        for (var n = 0; n < BacklogService.SafetyCeiling + 2; n++) Give(s, Add(s), Plan($"src/f{n}"));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogService.SafetyCeiling, _started.Count);

        // A number set while they run counts at once, and ends none.
        s.Configure(new BacklogSettings(true, 3));
        Assert.Equal((true, 3, BacklogService.SafetyCeiling), (s.IsLimitSet, s.MaxRunning, s.RunningCount));
        s.OnExited("p-" + _started[0], 0);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogService.SafetyCeiling, _started.Count);
    }

    [Fact]
    public async Task Without_a_set_limit_two_run_where_nothing_tells_the_machines_room()
    {
        var s = WithoutALimit(null);
        for (var n = 0; n < 4; n++) Give(s, Add(s), Plan($"src/f{n}"));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(2, _started.Count);
    }

    [Fact]
    public async Task Without_a_set_limit_an_agent_whose_account_runs_out_gets_two_places_and_the_users_word_one_more()
    {
        var isShort = true;
        var s = WithoutALimit(new NoRoomAtFirst { HasRoom = true }, agent => isShort && agent == BacklogAgents.Claude);
        var ids = Enumerable.Range(0, 5).Select(n =>
        {
            var id = Add(s);
            Give(s, id, Plan($"src/f{n}"));
            return id;
        }).ToList();
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(2, _started.Count);
        Assert.Contains("claude (alice) has nothing left", s.CapacityNow().Text);

        var wanted = ids.Except(_started).Last();
        s.StartNext(wanted, 1, byUser: true);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal((3, wanted), (_started.Count, _started[^1]));

        isShort = false;
        _time.Advance(TimeSpan.FromMinutes(2));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(5, _started.Count);
    }

    [Fact]
    public async Task What_holds_agents_back_names_the_accounts_their_end_and_what_the_user_can_do()
    {
        var now = _time.GetUtcNow();
        var until = new DateTimeOffset(now.Date.AddDays(1).AddHours(7).AddMinutes(29), TimeSpan.Zero);
        var refill = new DateTimeOffset(now.Date.AddDays(3).AddHours(6), TimeSpan.Zero);
        var shortage = new AccountShortage(["alice"], until, refill);
        var s = WithoutALimit(new NoRoomAtFirst { HasRoom = true });
        s.AskShortage = (agent, _) => Task.FromResult(agent == BacklogAgents.Claude ? shortage : null);
        for (var n = 0; n < 3; n++) Give(s, Add(s), Plan($"src/f{n}"));
        await s.TickAsync(CancellationToken.None);
        string Clock(DateTimeOffset at) => s.Formats().DayClock(at, _time.GetUtcNow());
        var text = s.CapacityNow().Text;
        Assert.Contains($"claude (alice) lasts until about {Clock(until.AddMinutes(-29))}, and the refill is {Clock(refill)}", text);
        Assert.Contains("Start now", text);
        Assert.Contains("bctl backlog limit", text);
        Assert.Contains("another claude account", text);

        shortage = new(["alice", "bob"], until, refill);
        _time.Advance(TimeSpan.FromMinutes(1));
        await s.TickAsync(CancellationToken.None);
        Assert.Contains("(alice, bob) together last until", s.CapacityNow().Text);
    }

    /// <summary>
    /// With every Claude account used up nothing of claude's starts, not even by the user's word, whatever the limit; agy's work goes on.
    /// The threads of a chat wait with the same reason, and all go on once an account has room.
    /// </summary>
    [Theory]
    [InlineData(5)]
    [InlineData(null)]
    public async Task Without_an_account_for_agents_claude_waits_and_says_why_while_agy_works(int? limit)
    {
        var why = "\"why\":\"alice: 86% used\"";
        var s = NewService(maxRunning: limit);
        s.Capacity = new NoRoomAtFirst { HasRoom = true };
        s.Accounts = new(new(_ => "/x/ai-usage", (_, _) => Task.FromResult<BeagleTerm.SessionServer.Capabilities.HostToolOutput?>(
            new($$"""{"accounts":[{"id":"a"}],{{why}}}""", 0))), _time);
        var (claude, agy) = (Add(s), Add(s, agent: BacklogAgents.Agy));
        Give(s, claude, Plan("src/a"));
        await s.TickAsync(CancellationToken.None);
        Assert.Empty(_started);
        Assert.Contains("alice: 86% used", s.CapacityNow().Text);
        Assert.Contains("alice: 86% used", s.TryTake("thread"));

        s.StartNext(claude, 1, byUser: true);
        Give(s, agy, Plan("src/b"));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([agy], _started);

        why = "\"pick\":\"a\",\"launch\":\"\"";
        _time.Advance(TimeSpan.FromMinutes(1));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([agy, claude], _started);
        Assert.Null(s.TryTake("thread"));
    }

    /// <summary>An item that leaves the agent open goes to one that can start: with no Claude account it is agy's.</summary>
    [Fact]
    public async Task Without_an_account_for_claude_an_open_item_starts_on_agy()
    {
        var s = NewService();
        s.HasAgent = _ => true;
        s.Accounts = new(new(_ => "/x/ai-usage", (_, _) => Task.FromResult<BeagleTerm.SessionServer.Capabilities.HostToolOutput?>(
            new("""{"accounts":[{"id":"a"}],"why":"alice: 86% used"}""", 0))), _time);
        var id = AddOpen(s);
        Give(s, id, Plan("src/a"));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Running, BacklogAgents.Agy), (State(s, id), s.Store.Get(id)!.Agent));
    }

    private string AddOpen(BacklogService s, string? agent = null, bool unassignedHost = false, string project = "a")
    {
        _time.Advance(TimeSpan.FromMilliseconds(1));
        return s.Add(new BacklogService.AddRequest(project, project, agent, "do it", null, null, BacklogPriority.Normal, null, null, null, UnassignedHost: unassignedHost)).Item!.Id;
    }

    [Theory]
    [InlineData("claude,agy", "", "claude")]
    [InlineData("claude,agy", "claude", "agy")]
    [InlineData("agy", "", "agy")]
    [InlineData("claude", "claude", "claude")]
    [InlineData("claude,agy", "claude,agy", "claude")]
    public async Task An_item_without_an_agent_starts_on_an_installed_one_whose_account_lasts(string installed, string isShort, string expected)
    {
        // Also with a limit the user set: the accounts still say which agent.
        var s = NewService(maxRunning: 5);
        s.HasAgent = installed.Split(',').Contains;
        s.AskShortage = (agent, _) => Task.FromResult(isShort.Split(',').Contains(agent) ? Short : null);
        var id = AddOpen(s);
        Give(s, id, Plan("src/a"));
        Assert.Null(s.Store.Get(id)!.Agent);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Running, expected), (State(s, id), s.Store.Get(id)!.Agent));

        // Queued again, it is open again.
        s.OnExited("p-" + id, 1);
        Assert.Equal(BacklogService.Outcome.Done, s.Retry(id).Outcome);
        Assert.Null(s.Store.Get(id)!.Agent);
    }

    [Fact]
    public async Task Without_any_agent_an_open_item_waits_and_says_so_and_holds_nobody_up()
    {
        var s = NewService();
        s.HasAgent = _ => false;
        var (open, named) = (AddOpen(s), AddOpen(s, BacklogAgents.Claude));
        Give(s, open, Plan("src/a"));
        Give(s, named, Plan("src/b"));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([named], _started);
        Assert.Equal((BacklogWaits.NoAgent, BacklogService.NoAgentText), s.WaitOf(s.Store.Get(open)!));

        s.HasAgent = _ => true;
        _time.Advance(TimeSpan.FromMinutes(2));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([named, open], _started);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_item_without_a_host_is_neither_planned_nor_started_until_a_host_takes_it(bool plansFirst)
    {
        var s = NewService(plansFirst: plansFirst);
        s.HasAgent = _ => true;
        var id = AddOpen(s, unassignedHost: true);
        await s.TickAsync(CancellationToken.None);
        Assert.Empty(_started);
        Assert.Equal((BacklogWaits.NoHost, BacklogService.NoHostText), s.WaitOf(s.Store.Get(id)!));
        Assert.Equal(BacklogService.Outcome.NoHost, s.SetPlan(id, Plan("src/a"), 0).Outcome);
        Assert.Equal([id], s.WithoutHost().Select(i => i.Id));

        Assert.Equal(BacklogService.Outcome.Done, s.TakeHere(id).Outcome);
        Assert.Empty(s.WithoutHost());
        if (plansFirst) Give(s, id, Plan("src/a"));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([id], _started);
        // Asked twice, it is one host's once.
        Assert.Equal(BacklogService.Outcome.Done, s.TakeHere(id).Outcome);
    }

    [Fact]
    public void One_without_a_host_that_is_held_back_is_not_given_away_and_stays_held_when_it_is_taken()
    {
        var s = NewService();
        var id = AddOpen(s, unassignedHost: true);
        s.SetHeld(id, true);
        Assert.Empty(s.WithoutHost());
        s.TakeHere(id);
        Assert.NotNull(s.Store.Get(id)!.HeldAt);
    }

    [Fact]
    public void One_that_has_no_host_keeps_no_other_item_from_being_ready()
    {
        var s = NewService();
        AddOpen(s, unassignedHost: true);
        var id = Add(s);
        Give(s, id, Plan("src/a"));
        Assert.Equal(BacklogStates.Ready, State(s, id));
    }

    [Fact]
    public void The_agent_that_was_picked_stays_when_the_user_chooses_it()
    {
        var s = NewService();
        var id = AddOpen(s);
        s.Store.Put(s.Store.Get(id)! with { Agent = BacklogAgents.Claude, AgentPicked = true, State = BacklogStates.Failed });
        Assert.Equal(BacklogService.Outcome.Done, s.Update(id, null, null, null, starts: i => new(BacklogAgents.Claude, i.Model, i.Effort)).Outcome);
        s.Retry(id);
        Assert.Equal((BacklogAgents.Claude, false), (s.Store.Get(id)!.Agent, s.Store.Get(id)!.AgentPicked));
    }

    [Fact]
    public void Another_agent_is_noted_and_the_same_one_changes_nothing()
    {
        var s = NewService();
        var id = Add(s);
        Give(s, id, Plan("src/a"));
        s.Update(id, null, null, null, starts: i => new(BacklogAgents.Agy, "gemini-helium-high", null));
        var item = s.Store.Get(id)!;
        // The plan is of the work, whoever does it.
        Assert.Equal((BacklogAgents.Agy, "gemini-helium-high", BacklogStates.Ready), (item.Agent, item.Model, item.State));
        s.Update(id, null, null, null, starts: _ => new(null, null, null));
        Assert.Null(s.Store.Get(id)!.Agent);
    }

    private sealed class NoRoomAtFirst : IBacklogCapacity
    {
        public bool HasRoom;
        public string Name => "test";
        public BacklogRoom Check(BacklogItem item) => new(HasRoom ? BacklogRoom.Free : BacklogRoom.Full, HasRoom ? null : "full");
        public Task<IBacklogGrant?> AcquireAsync(BacklogItem item, CancellationToken ct) => Task.FromResult<IBacklogGrant?>(null);
    }

    [Fact]
    public async Task What_the_user_started_waits_for_the_machine_and_keeps_its_word_when_a_start_came_to_nothing()
    {
        var s = NewService(maxRunning: 1);
        var room = new NoRoomAtFirst { HasRoom = true };
        s.Capacity = room;
        var (busy, wanted) = (Add(s), Add(s));
        Give(s, busy, Plan("src/busy"));
        await s.TickAsync(CancellationToken.None);
        Give(s, wanted, Plan("src/wanted"));
        s.StartNext(wanted, 1, byUser: true);
        room.HasRoom = false;
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([busy], _started);

        room.HasRoom = true;
        var starting = false;
        _worktrees.Making = () =>
        {
            if (starting) return;
            starting = true;
            s.SetPaused(null, true);
        };
        await s.TickAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Ready, true), (State(s, wanted), s.Store.Get(wanted)!.MayPassLimit));
        s.SetPaused(null, false);
        // Not before the folder of the start that came to nothing is gone.
        Assert.True(await s.SettledAsync(TimeSpan.FromSeconds(60)));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([busy, wanted], _started);
    }

    [Fact]
    public async Task A_new_item_is_entered_and_does_not_start_however_urgent()
    {
        var s = NewService();
        var id = Add(s, priority: BacklogPriority.Urgent);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Entered, NotReady.NoPlan), (State(s, id), Why(s, id)));
        Assert.Empty(_started);
    }

    [Fact]
    public void An_urgent_item_takes_the_place_of_ready_ones_but_not_of_urgent_or_running_ones_or_one_asked_for()
    {
        var s = NewService();
        var (one, two, other) = (Add(s), Add(s), Add(s));
        Give(s, one, Plan("src/one"));
        Give(s, two, Plan("src/two"));
        Give(s, other, Plan("src/three"));
        var urgent = Add(s, priority: BacklogPriority.Urgent);
        Give(s, urgent, Plan([.. Files("src/one"), .. Files("src/two")]));
        Assert.Equal((BacklogStates.Ready, BacklogStates.Entered, BacklogStates.Entered, BacklogStates.Ready), (State(s, urgent), State(s, one), State(s, two), State(s, other)));
        Assert.Equal(NotReady.Overlaps, Why(s, one));

        var second = Add(s, priority: BacklogPriority.Urgent);
        Give(s, second, Plan([.. Files("src/two"), .. Files("src/three")]));
        // It would have to displace an urgent one, so nobody gives way.
        Assert.Equal((BacklogStates.Entered, BacklogStates.Ready), (State(s, second), State(s, other)));

        Assert.Equal(BacklogService.Outcome.Done, s.StartNext(other, 1).Outcome);
        var third = Add(s, priority: BacklogPriority.Urgent);
        Give(s, third, Plan(Files("src/three")));
        Assert.Equal((BacklogStates.Entered, BacklogStates.Ready), (State(s, third), State(s, other)));
    }

    [Fact]
    public async Task Start_now_goes_first_with_the_plan_that_was_seen_and_only_when_ready()
    {
        var s = NewService(maxRunning: 1);
        var (first, second, entered) = (Add(s, priority: BacklogPriority.High), Add(s), Add(s));
        Give(s, first, Plan("src/one"));
        Give(s, second, Plan("src/two"));
        Assert.Equal(BacklogService.Outcome.NotReady, s.StartNext(entered, 0).Outcome);
        Assert.Equal(BacklogService.Outcome.Changed, s.StartNext(second, 0).Outcome);
        Assert.Equal(BacklogService.Outcome.Done, s.StartNext(second, 1).Outcome);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Ready, BacklogStates.Running), (State(s, first), State(s, second)));
        Assert.Null(s.Store.Get(second)!.StartAskedAt);
    }

    [Fact]
    public async Task An_item_the_user_put_back_stays_entered_frees_its_files_and_is_ready_again_only_when_let_go()
    {
        var s = NewService();
        var (one, two) = (Add(s), Add(s));
        Give(s, one, Plan("src"));
        Give(s, two, Plan(Files("src/two")));
        Assert.Equal((BacklogStates.Ready, NotReady.Overlaps), (State(s, one), Why(s, two)));
        s.StartNext(one, 1);
        Assert.Equal(BacklogService.Outcome.Done, s.SetHeld(one, true).Outcome);
        Assert.Equal((BacklogStates.Entered, NotReady.Held, BacklogStates.Ready), (State(s, one), Why(s, one), State(s, two)));
        Assert.Null(s.Store.Get(one)!.StartAskedAt);
        Give(s, one, Plan("docs"), revision: 1); // another plan does not let it go
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([two], _started);
        Assert.Equal((BacklogStates.Ready, BacklogService.Outcome.NotQueued), (s.SetHeld(one, false).Item!.State, s.SetHeld(two, true).Outcome));
    }

    [Fact]
    public void Without_a_planner_nothing_is_asked_and_everyone_up_the_chain_is_told()
    {
        var s = NewService();
        var (x, direct, second) = (Add(s), Add(s), Add(s));
        Give(s, x, Plan("x"));
        Give(s, direct, Plan("a") with { DependsOn = [x] });
        Give(s, second, Plan("b") with { DependsOn = [direct] });
        List<string> told = [];
        s.Changed = i => told.Add(i.Id);
        s.SetHeld(x, true);
        Assert.Equal(new ReadyVerdict(NotReady.WaitsFor, x), s.NotReadyBecause(s.Store.Get(direct)!));
        Assert.Null(s.Store.Get(direct)!.PlanAskedAt);
        // Nothing of theirs changed but what is said of them.
        Assert.Equal(new[] { x, direct, second }.Order(), told.Distinct().Order());
        told.Clear();
        s.Settle();
        Assert.Empty(told);
        s.SetHeld(x, false);
        Assert.Equal(new[] { x, direct, second }.Order(), told.Distinct().Order());
    }

    [Fact]
    public async Task What_the_user_put_back_or_is_asked_no_agent_lets_go_or_takes_away()
    {
        var s = NewService();
        var id = Add(s);
        Give(s, id, Plan("src") with { Questions = ["which?"] });
        Assert.Equal(BacklogService.Outcome.AsksUser, s.AskForPlan(id, byUser: false).Outcome);
        Assert.Equal(BacklogService.Outcome.AsksUser, s.Update(id, null, null, "something else", byUser: false).Outcome);
        Assert.Equal(BacklogService.Outcome.Done, s.Update(id, BacklogPriority.High, "Better title", null, byUser: false).Outcome);
        Assert.Equal(NotReady.Question, Why(s, id));

        var two = Add(s);
        Give(s, two, Plan("lib"));
        s.SetHeld(two, true, byUser: false);
        s.SetHeld(two, true); // the user means it too
        Assert.Equal(BacklogService.Outcome.UsersHold, s.SetHeld(two, false, byUser: false).Outcome);
        Assert.Equal(BacklogService.Outcome.UsersHold, s.AskForPlan(two, byUser: false).Outcome);
        Assert.Equal(BacklogStates.Ready, s.SetHeld(two, false).Item!.State);
        s.SetHeld(two, true, byUser: false);
        Assert.Equal(BacklogStates.Ready, s.SetHeld(two, false, byUser: false).Item!.State);

        // Its agent is at work: only the item says which files it changes.
        await s.TickAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Running, BacklogService.Outcome.AtWork), (State(s, two), s.Remove(two)));
        s.OnExited("p-" + two, 0);
        Assert.Equal(BacklogService.Outcome.Done, s.Remove(two));
    }

    [Fact]
    public void A_plans_question_waits_for_the_user_until_it_is_answered_put_back_or_planned_again()
    {
        var store = new BacklogStore(null);
        var s = NewService(store);
        string Asking(BacklogService of) => string.Join(' ', of.Store.List().Where(of.AsksUser).Select(i => i.Id));
        var id = Add(s);
        Give(s, Add(s), Plan("lib"));
        Assert.Equal("", Asking(s));
        Give(s, id, Plan("src") with { Questions = ["which?"] });
        Assert.Equal(id, Asking(s));

        s.SetHeld(id, true);
        Assert.Equal("", Asking(s));
        s.SetHeld(id, false);
        Assert.Equal(id, Asking(s));

        // The answer goes to the planner, whose next plan can ask again.
        s.AnswerPlan(id, 1, [new PlanReply("which?", "this one")]);
        Assert.Equal("", Asking(s));
        Give(s, id, Plan("src") with { Questions = ["and where?"] }, revision: 2);
        Assert.Equal(id, Asking(s));
        s.AskForPlan(id);
        Assert.Equal(id, Asking(s)); // nobody here writes another
        s.PlanWriter = new NoWriter();
        Assert.Equal("", Asking(s));
        s.PlanWriter = null;
        Give(s, id, Plan("src"), revision: 3);
        Assert.Equal((BacklogStates.Ready, ""), (State(s, id), Asking(s)));

        // Without plans nothing reads them, so nobody is asked.
        var two = Add(s);
        Give(s, two, Plan("doc") with { Questions = ["who?"] });
        Assert.Equal(two, Asking(s));
        Assert.Equal("", Asking(NewService(store, plansFirst: false)));
    }

    private sealed class NoWriter : IPlanWriter
    {
        public Task<PlanAnswer> WriteAsync(PlanRequest request, string folder, string commit, CancellationToken ct) => throw new NotSupportedException();
        public Task<OverviewAnswer> LookOverAsync(OverviewRequest request, string folder, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public void Only_an_answer_to_this_plan_answers_it()
    {
        var s = NewService();
        var id = Add(s);
        bool Answered() => s.Store.Get(id)!.PlanAnswered;
        var asks = Plan("src") with { Questions = ["which?", "where?", "which?"] };
        Give(s, id, asks);
        Assert.Equal(["which?", "where?"], s.Store.Get(id)!.Plan!.Questions);
        s.AnswerPlan(id, 1, [new PlanReply("which?", "this one")]);
        Assert.False(Answered());
        s.AnswerPlan(id, 2, [new PlanReply("where?", "here")]);
        Assert.True(Answered());

        // The next plan asks one of them again: neither a new plan being asked for nor half an answer makes the old word count.
        Give(s, id, asks, revision: 3);
        s.AskForPlan(id);
        Assert.False(Answered());
        s.AnswerPlan(id, 4, [new PlanReply("where?", "there")]);
        Assert.False(Answered());
        s.AnswerPlan(id, 5, [new PlanReply("which?", "that one")]);
        Assert.True(Answered());

        // What was answered is not asked again, whether the planner has gone or its try failed.
        Assert.False(s.AsksUser(s.Store.Get(id)! with { PlanAskedAt = null }));
        s.PlanWriter = new NoWriter();
        Assert.False(s.AsksUser(s.Store.Get(id)! with { PlanAskedAt = null }));
        // An answer from before it said which plan it was for is asked for again.
        Assert.False((s.Store.Get(id)! with { PlanAnswers = [new PlanReply("which?", "a"), new PlanReply("where?", "b")] }).PlanAnswered);

        Assert.Contains("longer", s.SetPlan(id, Plan("src") with { Questions = [new string('q', BacklogService.MaxAnswerText + 1)] }, 6).Problem);
        var many = Plan("src") with { Questions = [.. Enumerable.Range(0, BacklogService.MaxAnswers + 1).Select(i => $"q{i}")] };
        Assert.Contains("questions", s.SetPlan(id, many, 6).Problem);
        Assert.NotNull(s.SetPlan(id, Plan("src") with { Questions = ["a\0b"] }, 6).Problem);
        string? Offered(PlanChoices choices) => s.SetPlan(id, Plan("src") with { Questions = ["q"], Choices = [choices] }, 6).Problem;
        Assert.Contains("options", Offered(new("q", [.. Enumerable.Range(0, 9).Select(i => new PlanOption($"o{i}"))])));
        Assert.Contains("twice", Offered(new("q", [new("a"), new("a")])));
        Assert.Contains("label", Offered(new("q", [new(new string('a', 81))])));
        Assert.Contains("300", Offered(new("q", [new("a")], Why: new string('w', 301))));
    }

    [Fact]
    public async Task An_item_waits_only_for_what_can_come_and_goes_on_when_the_landed_one_is_cleared()
    {
        var s = NewService();
        var (one, two, three) = (Add(s), Add(s), Add(s));
        Assert.Contains("not in the backlog", s.SetPlan(one, Plan("a") with { DependsOn = ["nobody"] }, 0).Problem);
        Assert.Contains("waits for itself", s.SetPlan(one, Plan("a") with { DependsOn = [one] }, 0).Problem);
        Give(s, one, Plan("a"));
        Give(s, two, Plan("b") with { DependsOn = [one] });
        Give(s, three, Plan("c") with { DependsOn = [two] });
        Assert.Contains("waits for itself", s.SetPlan(one, Plan("a") with { DependsOn = [three] }, 1).Problem);

        await s.TickAsync(CancellationToken.None);
        Assert.Equal([one], _started);
        s.OnExited("p-" + one, 0);
        s.SetLanding(one, BacklogLanding.Landed);
        Assert.Equal(1, s.ClearEnded(null).Removed);
        Assert.Empty(s.Store.Get(two)!.Plan!.DependsOn);
        // One written meanwhile still names it.
        Give(s, two, Plan("b") with { DependsOn = [one] }, revision: 1);
        Assert.Empty(s.Store.Get(two)!.Plan!.DependsOn);
        Assert.Equal((BacklogStates.Ready, NotReady.WaitsFor), (State(s, two), Why(s, three)));

        await s.TickAsync(CancellationToken.None);
        s.OnExited("p-" + two, 0);
        s.SetLanding(two, BacklogLanding.GivenUp);
        Assert.Equal((NotReady.NeedsMissing, two), (s.NotReadyBecause(s.Store.Get(three)!)!.Why, s.NotReadyBecause(s.Store.Get(three)!)!.ItemId));
    }

    [Fact]
    public void Without_plans_an_item_held_back_stays_back_until_it_is_let_go()
    {
        var store = new BacklogStore(null);
        var with = NewService(store);
        var (one, two) = (Add(with), Add(with));
        with.SetHeld(one, true);
        var without = NewService(store, plansFirst: false);
        Assert.Equal(BacklogStates.Queued, State(without, two));
        Assert.Equal(BacklogStates.Entered, State(without, one));
        Assert.Equal(BacklogStates.Queued, without.SetHeld(one, false).Item!.State);
    }

    [Fact]
    public async Task Naming_a_file_as_shared_lets_an_item_go_that_was_marked_because_of_it()
    {
        var s = NewService();
        var id = Add(s);
        Give(s, id, Plan("src/one", "docs/DESIGN.md"));
        s.MainMoved("a", Commit('b'), _ => ["docs/DESIGN.md"]);
        Assert.Equal((BacklogStates.Entered, NotReady.CodeChanged), (State(s, id), Why(s, id)));

        // Main stands still.
        s.SetPlanSettings(null, "a", [new SharedPath("docs/DESIGN.md", "Keep both changes.")]);
        Assert.Equal(BacklogStates.Ready, State(s, id));
        Assert.Empty(s.ChangedSince(s.Store.Get(id)!));

        s.ReadMain = (_, _, _) => Task.FromResult(new MainNow(Commit('b'), ["docs/DESIGN.md"]));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([id], _started);
        Assert.Equal(Commit('b'), _worktrees.At[id]);
    }

    [Fact]
    public void Another_task_needs_another_plan_and_the_users_shared_files_do_not_overlap()
    {
        var s = NewService();
        var (one, two) = (Add(s), Add(s));
        Give(s, one, Plan(["src/one", .. Files("docs/states")]));
        Give(s, two, Plan(["src/two", .. Files("docs/states")]));
        Assert.Equal(NotReady.Overlaps, Why(s, two));
        Assert.Equal(BacklogService.Outcome.Done, s.SetPlanSettings(null, "a", [new SharedPath("docs/states", "Write it again")]));
        Assert.Equal(BacklogStates.Ready, State(s, two));

        s.Update(two, null, null, "do something else");
        Assert.Equal((BacklogStates.Entered, NotReady.NoPlan), (State(s, two), Why(s, two)));
        // The plan somebody was writing for the old task.
        Assert.Equal(BacklogService.Outcome.Changed, s.SetPlan(two, Plan("src/two"), 1).Outcome);
    }

    [Fact]
    public async Task A_planned_item_is_ready_and_works_on_a_copy_of_the_commit_its_plan_was_checked_against()
    {
        var s = NewService();
        var id = Add(s);
        Give(s, id, Plan("src/one"));
        Assert.Equal(BacklogStates.Ready, State(s, id));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, State(s, id));
        Assert.Equal(Commit('a'), _worktrees.At[id]);
    }

    [Fact]
    public async Task Two_that_change_the_same_files_are_never_ready_together_and_the_second_waits_until_the_first_has_landed()
    {
        var s = NewService();
        var (first, second) = (Add(s), Add(s));
        Give(s, second, Plan(Files("src/one")));
        Give(s, first, Plan("src/one"));
        // Whoever is ready keeps its place.
        Assert.Equal((BacklogStates.Entered, BacklogStates.Ready), (State(s, first), State(s, second)));
        var why = s.NotReadyBecause(s.Store.Get(first)!)!;
        Assert.Equal((NotReady.Overlaps, second), (why.Why, why.ItemId));

        await s.TickAsync(CancellationToken.None);
        Assert.Equal([second], _started);
        s.OnExited("p-" + second, 0);
        _live.Remove("p-" + second);
        await s.TickAsync(CancellationToken.None);
        // Its agent is gone, its work is not on main yet.
        Assert.Equal((BacklogStates.Finished, BacklogStates.Entered), (State(s, second), State(s, first)));
        Assert.Equal(0, s.ClearEnded(null).Removed);

        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(second, BacklogLanding.Landed));
        Assert.Equal(BacklogStates.Ready, State(s, first));
    }

    private BacklogAgentFacts Rests(bool said = true) => new("ready", OwnWord: said, TurnEnded: said, WakeUps: said ? 0 : null, Asked: said ? false : null,
        IdleSince: said ? _time.GetUtcNow().UtcDateTime : null);
    private static readonly BacklogAgentFacts Works = new("working", OwnWord: true), AtAPrompt = new("needs-input", OwnWord: true);

    /// <summary>One whose agent rests with its terminal open, freed by the user, and one with the same files that is ready because of it.</summary>
    private async Task<(BacklogService Service, string Open, string Next, Dictionary<string, BacklogAgentFacts?> Facts)> OneOpenOneReady()
    {
        var facts = new Dictionary<string, BacklogAgentFacts?>();
        var s = NewService();
        s.FactsOf = facts.GetValueOrDefault;
        var open = Add(s);
        Give(s, open, Plan("src/one"));
        await s.TickAsync(CancellationToken.None);
        var next = Add(s);
        Give(s, next, Plan(Files("src/one")));
        facts["p-" + open] = Works;
        Assert.Equal(BacklogService.Outcome.NotQueued, s.SetLanding(open, BacklogLanding.Landed));
        facts["p-" + open] = AtAPrompt;
        Assert.Equal(BacklogService.Outcome.NotQueued, s.SetLanding(open, BacklogLanding.Landed));
        Assert.Equal((BacklogStates.Entered, NotReady.Overlaps), (State(s, next), Why(s, next)));
        facts["p-" + open] = Rests();
        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(open, BacklogLanding.Landed));
        Assert.Equal((BacklogStates.Running, BacklogStates.Ready), (State(s, open), State(s, next)));
        return (s, open, next, facts);
    }

    [Fact]
    public async Task An_open_agent_the_user_calls_done_holds_nothing_and_keeps_that_when_its_terminal_ends()
    {
        var (s, open, next, _) = await OneOpenOneReady();
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([open, next], _started);
        Assert.False(s.MaySettle(s.Store.Get(open)!));
        // Its files are free already; that its task is not solved may still be said.
        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(open, BacklogLanding.GivenUp));
        Assert.Equal((BacklogLanding.Landed, true), (s.Store.Get(open)!.Landing, s.Store.Get(open)!.Unsolved));
        s.OnExited("p-" + open, 0);
        Assert.Equal((BacklogStates.Finished, BacklogLanding.Landed), (State(s, open), s.Store.Get(open)!.Landing));
    }

    [Fact]
    public async Task An_item_called_not_solved_while_its_agent_works_holds_its_files_until_that_rests_and_its_terminal_goes_on()
    {
        var facts = new Dictionary<string, BacklogAgentFacts?>();
        var s = NewService();
        s.FactsOf = facts.GetValueOrDefault;
        var open = Add(s);
        Assert.Equal(BacklogService.Outcome.NotQueued, s.SetLanding(open, BacklogLanding.GivenUp));
        Give(s, open, Plan("src/one"));
        await s.TickAsync(CancellationToken.None);
        var next = Add(s);
        Give(s, next, Plan(Files("src/one")));
        facts["p-" + open] = Works;
        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(open, BacklogLanding.GivenUp));
        _time.Advance(BacklogService.IdleGrace);
        await s.TickAsync(CancellationToken.None);
        var now = s.Store.Get(open)!;
        Assert.Equal((BacklogStates.Running, true, true, BacklogStates.Entered), (now.State, now.Unsolved, now.HoldsFiles, State(s, next)));

        facts["p-" + open] = Rests();
        await s.TickAsync(CancellationToken.None);
        _time.Advance(BacklogService.IdleGrace);
        await s.TickAsync(CancellationToken.None);
        now = s.Store.Get(open)!;
        Assert.Equal((BacklogStates.Running, true, false), (now.State, now.Unsolved, now.HoldsFiles));
        Assert.NotEqual(BacklogStates.Entered, State(s, next));

        // It was solved after all.
        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(open, BacklogLanding.Landed));
        s.OnExited("p-" + open, 0);
        Assert.True(s.Store.Get(open)!.Succeeded);
    }

    [Theory]
    [InlineData("rests")]
    [InlineData("asks")]
    [InlineData("screen")] // only its screen says that its turn is over
    public async Task What_an_agent_says_of_its_own_item_within_its_turn_counts_once_that_is_over(string how)
    {
        var facts = new Dictionary<string, BacklogAgentFacts?>();
        var s = NewService();
        s.FactsOf = facts.GetValueOrDefault;
        var open = Add(s);
        Give(s, open, Plan("src/one"));
        await s.TickAsync(CancellationToken.None);
        var next = Add(s);
        Give(s, next, Plan(Files("src/one")));
        facts["p-" + open] = Works;
        Assert.Equal(BacklogService.Outcome.NotQueued, s.SetLanding(open, BacklogLanding.Landed, "p-other"));
        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(open, BacklogLanding.Landed, "p-" + open));
        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(open, BacklogLanding.Landed, "p-" + open));
        _time.Advance(BacklogService.IdleGrace);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal((true, BacklogStates.Entered), (s.Store.Get(open)!.HoldsFiles, State(s, next)));

        facts["p-" + open] = how switch { "asks" => Rests() with { Asked = true }, "screen" => Rests(said: false), _ => Rests() };
        await s.TickAsync(CancellationToken.None);
        Assert.True(s.Store.Get(open)!.HoldsFiles);
        _time.Advance(BacklogService.IdleGrace);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Running, BacklogLanding.Landed, false), (State(s, open), s.Store.Get(open)!.Landing, s.Store.Get(open)!.HoldsFiles));
        Assert.NotEqual(BacklogStates.Entered, State(s, next));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the user gave it more to do: what it said before is over
    public async Task What_an_agent_said_outlives_a_turn_that_mail_begins_and_not_one_of_the_user(bool byUser)
    {
        var facts = new Dictionary<string, BacklogAgentFacts?>();
        var s = NewService();
        s.FactsOf = facts.GetValueOrDefault;
        var open = Add(s);
        Give(s, open, Plan("src/one"));
        await s.TickAsync(CancellationToken.None);
        facts["p-" + open] = Works;
        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(open, BacklogLanding.Landed, "p-" + open));
        async Task Rest()
        {
            facts["p-" + open] = Rests() with { UserPromptAt = facts["p-" + open]!.UserPromptAt };
            await s.TickAsync(CancellationToken.None);
            _time.Advance(BacklogService.IdleGrace);
            await s.TickAsync(CancellationToken.None);
        }
        await Rest();
        Assert.False(s.Store.Get(open)!.HoldsFiles);

        // As on 30 December: a message came eleven minutes after its word had counted.
        _time.Advance(TimeSpan.FromMinutes(11));
        facts["p-" + open] = Works with { UserPromptAt = byUser ? _time.GetUtcNow().UtcDateTime : null };
        await s.TickAsync(CancellationToken.None);
        Assert.True(s.Store.Get(open)!.HoldsFiles);
        await Rest();
        Assert.Equal(byUser, s.Store.Get(open)!.HoldsFiles);
        Assert.Equal(byUser ? null : BacklogLanding.Landed, s.Store.Get(open)!.LandingSaid);
    }

    [Theory]
    [InlineData("works")]
    [InlineData("rests")] // it worked between two looks, and rests again
    [InlineData("asks")] // its turn stands at a prompt already
    [InlineData("cut")] // its turn was cut short, and nothing says when
    public async Task An_open_agent_that_goes_on_holds_its_files_again(string seen)
    {
        var (s, open, next, facts) = await OneOpenOneReady();
        _time.Advance(TimeSpan.FromSeconds(30));
        facts["p-" + open] = seen switch { "rests" => Rests(), "asks" => AtAPrompt, "cut" => new("ready"), _ => Works };
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([open], _started);
        Assert.Equal((null, BacklogStates.Entered, NotReady.Overlaps), (s.Store.Get(open)!.Landing, State(s, next), Why(s, next)));
        s.OnExited("p-" + open, 0);
        Assert.Equal(BacklogLanding.Waiting, s.Store.Get(open)!.Landing);
    }

    [Theory]
    [InlineData(false)] // while main is read for the start
    [InlineData(true)] // while the copy to work in is made
    public async Task An_agent_that_goes_on_while_another_one_starts_in_its_files_comes_first(bool late)
    {
        var (s, open, next, facts) = await OneOpenOneReady();
        void GoOn() => facts["p-" + open] = Works;
        if (late) _worktrees.Making = GoOn;
        else s.ReadMain = (_, since, _) => { GoOn(); return Task.FromResult(new MainNow(since, [])); };
        var beside = Add(s);
        Give(s, beside, Plan("src/two"));
        string? whenBesideStarts = null;
        s.Changed = i => { if (i.Id == beside && i.State == BacklogStates.Starting) whenBesideStarts ??= State(s, next); };
        await s.TickAsync(CancellationToken.None);
        // The one that lost its files is Entered at once, and keeps nobody else from starting.
        Assert.Equal(BacklogStates.Entered, whenBesideStarts);
        Assert.Equal([open, beside], _started);
        Assert.Equal((BacklogStates.Running, BacklogStates.Entered, NotReady.Overlaps), (State(s, open), State(s, next), Why(s, next)));
    }

    [Fact]
    public async Task Main_that_moved_in_the_plans_area_is_seen_at_the_start_and_the_next_item_goes()
    {
        var s = NewService();
        var (stale, fine) = (Add(s), Add(s));
        Give(s, stale, Plan("src/one"));
        Give(s, fine, Plan("src/two"));
        s.ReadMain = (_, _, _) => Task.FromResult(new MainNow(Commit('b'), ["src/one/x.cs"]));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([fine], _started);
        Assert.Equal((BacklogStates.Entered, NotReady.CodeChanged), (State(s, stale), Why(s, stale)));
        // Nothing of its own changed, so it starts from what main is now.
        Assert.Equal(Commit('b'), _worktrees.At[fine]);
    }

    [Fact]
    public async Task Where_main_changes_more_often_than_a_plan_may_be_looked_at_the_item_starts_and_its_agent_is_told()
    {
        var s = NewService();
        string? told = null;
        var start = s.Start!;
        s.Start = (item, name, folder, ct) => { told = item.Prompt; return start(item, name, folder, ct); };
        var id = Add(s);
        Give(s, id, Plan("src/one"));
        s.Store.Put(s.Store.Get(id)! with { PlanLooks = [_time.GetUtcNow().UtcDateTime] });
        s.MainMoved("a", Commit('b'), _ => ["src/one/x.cs"]);
        Assert.Equal(BacklogStates.Ready, State(s, id));
        // And once more, between the last look at main and the start; of a part of it git could not say what it was.
        s.ReadMain = (_, _, _) => Task.FromResult(new MainNow(Commit('c'), ["src/one/x.cs", "src/one/y.cs", "docs/z.md", .. BacklogMain.Everything]));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([id], _started);
        Assert.Equal(Commit('c'), _worktrees.At[id]);
        Assert.Contains("src/one/x.cs, src/one/y.cs, any file (git could not say which).", told);
        Assert.Contains($"This folder is at commit {Commit('c')}; this work was planned against an earlier one.", told);
        Assert.DoesNotContain("docs/z.md", told);
    }

    [Fact]
    public async Task One_that_starts_beside_work_in_a_few_of_its_files_is_told_which_whose_and_how_to_merge()
    {
        var s = NewService();
        var told = new Dictionary<string, string>();
        var start = s.Start!;
        s.Start = (item, name, folder, ct) => { told[item.Id] = item.Prompt; return start(item, name, folder, ct); };
        var first = Add(s);
        Give(s, first, Plan("src/one.cs", "src/both.cs"));
        await s.TickAsync(CancellationToken.None);
        var (second, third) = (Add(s), Add(s));
        Give(s, second, Plan("src/two.cs", "src/both.cs"));
        Give(s, third, Plan("src/three.cs") with { ReliesOn = ["src/both.cs"] });
        s.Update(first, null, "Sign-in", null);
        await s.TickAsync(CancellationToken.None);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([first, second, third], _started);
        Assert.Contains($"\n- “{s.Store.Get(first)!.Title}” ({first}): src/both.cs\n", told[second]);
        Assert.Contains("merge main often, keep both sides' changes, and run the file's tests after a merge", told[second]);
        Assert.DoesNotContain("in other files", told[second]);
        // The first had nobody beside it, and the third only reads what the others change.
        Assert.All([first, third], id => Assert.Contains("at the same time, in other files.", told[id]));
        Assert.All([first, third], id => Assert.DoesNotContain("not on main yet changes", told[id]));
    }

    [Fact]
    public async Task Main_that_moves_while_it_is_read_is_read_once_more_so_the_agent_has_the_changes_it_is_told_of()
    {
        var s = NewService();
        var id = Add(s);
        Give(s, id, Plan("src/one"));
        s.Store.Put(s.Store.Get(id)! with { PlanLooks = [_time.GetUtcNow().UtcDateTime] });
        var reads = 0;
        s.ReadMain = (_, since, _) =>
        {
            if (reads++ > 0) return Task.FromResult(new MainNow(Commit('b'), ["src/one/x.cs"]));
            s.MainMoved("a", Commit('b'), _ => ["src/one/x.cs"]);
            return Task.FromResult(new MainNow(since, []));
        };
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([id], _started);
        Assert.Equal((2, Commit('b')), (reads, _worktrees.At[id]));
    }

    [Fact]
    public async Task A_plan_written_while_main_was_read_is_looked_at_itself()
    {
        var s = NewService();
        var id = Add(s);
        Give(s, id, Plan("src/one"));
        var reads = 0;
        s.ReadMain = (_, _, _) =>
        {
            if (reads++ == 0) Give(s, id, Plan("src/other"), revision: 1);
            return Task.FromResult(new MainNow(Commit('b'), ["src/other/x.cs"]));
        };
        await s.TickAsync(CancellationToken.None);
        Assert.Empty(_started);
        Assert.Equal((2, BacklogStates.Entered, NotReady.CodeChanged), (reads, State(s, id), Why(s, id)));
    }

    [Fact]
    public async Task An_unreadable_main_holds_the_item_back_says_so_and_is_read_again()
    {
        var s = NewService();
        var id = Add(s);
        Give(s, id, Plan("src/one"));
        s.ReadMain = (_, _, _) => throw new IOException("gone");
        await s.TickAsync(CancellationToken.None);
        Assert.Empty(_started);
        Assert.Equal((BacklogStates.Ready, "The project's main branch can't be read"), (State(s, id), s.Store.Get(id)!.Reason));

        s.ReadMain = null;
        _time.Advance(BacklogService.MainRetry);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([id], _started);
    }

    [Fact]
    public async Task Main_is_not_read_while_nothing_could_start()
    {
        var s = NewService(maxRunning: 1);
        var (first, second) = (Add(s), Add(s));
        Give(s, first, Plan("src/one"));
        Give(s, second, Plan("src/two"));
        var reads = 0;
        s.ReadMain = (_, since, _) => { reads++; return Task.FromResult(new MainNow(since, [])); };
        await s.TickAsync(CancellationToken.None);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([first], _started);
        Assert.Equal(1, reads);
    }

    [Fact]
    public void Main_moving_elsewhere_keeps_an_item_ready_against_the_new_commit()
    {
        var s = NewService();
        var (hit, clear) = (Add(s), Add(s));
        Give(s, hit, Plan("src/one"));
        Give(s, clear, Plan("src/two"));
        s.MainMoved("a", Commit('b'), _ => ["src/one/x.cs", "CHANGELOG.md"]);
        Assert.Equal((BacklogStates.Entered, BacklogStates.Ready), (State(s, hit), State(s, clear)));
        Assert.Equal((Commit('a'), Commit('b')), (s.Store.Get(hit)!.Plan!.CheckedCommit, s.Store.Get(clear)!.Plan!.CheckedCommit));
    }

    [Fact]
    public void A_plan_that_was_replaced_meanwhile_is_not_overwritten_and_a_bad_one_is_refused_in_words()
    {
        var s = NewService();
        var id = Add(s);
        Give(s, id, Plan("src/one"));
        Assert.Equal(BacklogService.Outcome.Changed, s.SetPlan(id, Plan("src/two"), 0).Outcome);
        Assert.Equal(["src/one"], s.Store.Get(id)!.Plan!.Touches);

        foreach (var bad in new[] { Plan(), Plan("../out"), Plan("x") with { CheckedCommit = "--upload-pack=x" }, Plan("x") with { Summary = " " },
            Plan([.. Enumerable.Range(0, BacklogService.MaxPlanPaths + 1).Select(n => "f" + n)]) })
        {
            var (outcome, _, problem) = s.SetPlan(id, bad, 1);
            Assert.Equal(BacklogService.Outcome.Refused, outcome);
            Assert.False(string.IsNullOrEmpty(problem));
        }
    }

    [Fact]
    public async Task A_plan_may_say_that_it_changes_nothing_and_an_empty_one_is_told_how()
    {
        var s = NewService();
        var (busy, report) = (Add(s), Add(s));
        Give(s, busy, Plan("."));
        await s.TickAsync(CancellationToken.None);

        Assert.Contains("changesNothing", s.SetPlan(report, Plan(), 0).Problem);
        Assert.Contains("leave one of the two out", s.SetPlan(report, Plan("src") with { ChangesNothing = true }, 0).Problem);
        Give(s, report, Plan() with { ChangesNothing = true, ReliesOn = ["src"] });
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([busy, report], _started);

        // Nothing of it has to get to main, while another one's work has to.
        s.OnExited("p-" + report, 0);
        s.OnExited("p-" + busy, 0);
        Assert.Equal((BacklogLanding.Landed, BacklogLanding.Waiting), (s.Store.Get(report)!.Landing, s.Store.Get(busy)!.Landing));
    }

    [Theory]
    [InlineData(true, false)] // its agent changed a file after all
    [InlineData(false, true)] // or made a commit
    public async Task What_a_plan_that_changes_nothing_did_all_the_same_has_to_land(bool changed, bool worked)
    {
        var s = NewService();
        var report = Add(s);
        Give(s, report, Plan() with { ChangesNothing = true });
        await s.TickAsync(CancellationToken.None);
        s.Store.Put(s.Store.Get(report)! with { ChangedPaths = changed ? ["src/one"] : [], Worked = worked });
        s.OnExited("p-" + report, 0);
        Assert.Equal(BacklogLanding.Waiting, s.Store.Get(report)!.Landing);
    }

    [Fact]
    public void Items_of_an_older_build_are_entered_and_none_is_lost_and_without_plans_they_are_in_line_again()
    {
        var db = Path.Combine(_temp.Path, "backlog.db");
        var old = NewService(new BacklogStore(db), plansFirst: false);
        var (one, two) = (Add(old), Add(old));
        Assert.Equal(BacklogStates.Queued, State(old, one));

        var now = NewService(new BacklogStore(db));
        Assert.Equal((BacklogStates.Entered, BacklogStates.Entered), (State(now, one), State(now, two)));
        Give(now, one, Plan("src/one"));

        var back = NewService(new BacklogStore(db), plansFirst: false);
        Assert.Equal((BacklogStates.Queued, BacklogStates.Queued), (State(back, one), State(back, two)));
    }

    [Fact]
    public void A_daemon_killed_between_the_check_and_the_terminal_leaves_no_start_behind()
    {
        var db = Path.Combine(_temp.Path, "backlog.db");
        var store = new BacklogStore(db);
        var s = NewService(store);
        var id = Add(s);
        Give(s, id, Plan("src/one"));
        store.Put(store.Get(id)! with { State = BacklogStates.Starting });

        var next = NewService(new BacklogStore(db));
        Assert.Equal(BacklogStates.Entered, State(next, id));
        // Weighed like any other: main may have moved while no daemon ran.
        next.Settle();
        Assert.Equal(BacklogStates.Ready, State(next, id));
        Assert.Empty(_started);
    }
}
