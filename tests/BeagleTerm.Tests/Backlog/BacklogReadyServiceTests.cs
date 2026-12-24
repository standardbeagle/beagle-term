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

        public Task<BacklogWorktree?> CreateAsync(string checkout, string itemId, CancellationToken ct, Func<BacklogWorktree, bool>? record = null, string? at = null)
        {
            var planned = new BacklogWorktree(Path.Combine(root, "worktrees", itemId), "bl/" + itemId, at ?? "head", checkout);
            if (record is not null && !record(planned)) throw new BacklogWorktreeNotRecordedException();
            Directory.CreateDirectory(Path.Combine(planned.Path, ".git"));
            At[itemId] = at;
            return Task.FromResult<BacklogWorktree?>(planned);
        }

        public Task<string> CleanupAsync(BacklogWorktree worktree, CancellationToken ct) => Task.FromResult("removed");
    }

    private BacklogService NewService(BacklogStore? store = null, bool plansFirst = true, int maxRunning = 5) => new(store ?? new BacklogStore(null), _time, maxRunning, plansFirst)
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

    private string Add(BacklogService s, string project = "a", string priority = BacklogPriority.Normal)
    {
        _time.Advance(TimeSpan.FromMilliseconds(1));
        return s.Add(new BacklogService.AddRequest(project, project, BacklogAgents.Claude, "do it", null, null, priority, null, null, null)).Item!.Id;
    }

    private WorkPlan Plan(params string[] touches) => new() { Summary = "change it", Touches = touches, CheckedCommit = Commit('a'), CheckedAt = _time.GetUtcNow().UtcDateTime, Revision = 0, WrittenBy = "agent", WrittenAt = _time.GetUtcNow().UtcDateTime };

    private static void Give(BacklogService s, string id, WorkPlan plan, int revision = 0)
    {
        var (outcome, _, problem) = s.SetPlan(id, plan, revision);
        Assert.Null(problem);
        Assert.Equal(BacklogService.Outcome.Done, outcome);
    }

    private static string State(BacklogService s, string id) => s.Store.Get(id)!.State;
    private static string? Why(BacklogService s, string id) => s.NotReadyBecause(s.Store.Get(id)!)?.Why;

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
        Give(s, second, Plan("src/one/two.cs"));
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
    public void Files_an_agent_really_changes_send_a_ready_item_back()
    {
        var s = NewService();
        var (running, ready) = (Add(s), Add(s));
        Give(s, running, Plan("src/one"));
        Give(s, ready, Plan("src/two"));
        s.SetChangedPaths(running, ["src/two/x.cs"]);
        // The later one gives way.
        Assert.Equal((BacklogStates.Ready, BacklogStates.Entered), (State(s, running), State(s, ready)));
        Assert.Equal(NotReady.Overlaps, Why(s, ready));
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
