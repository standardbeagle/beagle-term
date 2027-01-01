using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// The backlog's admission loop (docs/design/backlog/DESIGN.md): capacity and the running cap gate starts, pause blocks
/// globally and per project, order and fairness, a failed start returns to the queue with its reason, and the queue
/// and its switches survive a restart. Starts are a fake; ticks are driven by hand (<see cref="BacklogService.NudgeOnChange"/>
/// off), so nothing here depends on timing.
/// </summary>
public sealed class BacklogServiceTests : IDisposable
{
    private readonly TestTempDir _rootTemp = TestTempDir.Create("backlog");
    private string _root => _rootTemp.Path;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
    private readonly List<string> _started = [];
    private readonly HashSet<string> _live = [];
    /// <summary>The folder each started item's terminal was started in, by item id.</summary>
    private readonly Dictionary<string, string> _ranIn = [];
    private Func<BacklogItem, BacklogStartResult>? _startResult;

    public void Dispose()
    {
        _rootTemp.Dispose();
    }

    private string Db => Path.Combine(_root, "backlog.db");

    /// <summary>The processes of the session servers that have ended (<see cref="NewService"/>'s <c>pid</c>).</summary>
    private readonly HashSet<int> _gone = [];

    private BacklogService NewService(string? path = null, int maxRunning = 2, string instance = "daemon-1", int? pid = null)
    {
        var service = new BacklogService(new BacklogStore(path), _time, maxRunning,
            owner: pid is { } p ? new BacklogOwner(p, p) : null, ownerLives: o => !_gone.Contains(o.Pid))
        {
            NudgeOnChange = false,
            Formats = () => new("en-GB", "Asia/Kolkata", "h23", 1),
            InstanceId = instance,
            IsLive = pid => _live.Contains(pid),
            ProjectRoot = Checkout,
        };
        service.Start = (item, title, cwd, ct) =>
        {
            _ranIn[item.Id] = cwd;
            var result = _startResult?.Invoke(item) ?? BacklogStartResult.Started("p-" + item.Id);
            if (result.ProcessId is { } pid)
            {
                _started.Add(item.Id);
                _live.Add(pid);
            }
            return Task.FromResult(result);
        };
        return service;
    }

    /// <summary>Each project's checkout: a real folder under the test's root, the top of its own working tree.</summary>
    private string Checkout(string project)
    {
        var dir = Path.Combine(_root, "checkouts", project);
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        return dir;
    }

    private sealed class FakeWorktrees(string root) : IBacklogWorktrees
    {
        public readonly List<string> Created = [];
        public readonly List<string> CleanedUp = [];
        public string CleanupState = "removed";
        public bool OutsideGit;
        /// <summary>git fails after the worktree was written down.</summary>
        public bool Fails;

        public Task<BacklogWorktree?> CreateAsync(string checkout, string itemId, CancellationToken ct, Func<BacklogWorktree, bool>? record = null, string? at = null)
        {
            if (OutsideGit) return Task.FromResult<BacklogWorktree?>(null);
            var path = Path.Combine(root, "worktrees", itemId);
            var planned = new BacklogWorktree(path, "bl/" + itemId, "base", checkout);
            if (record is not null && !record(planned)) throw new BacklogWorktreeNotRecordedException();
            if (Fails) throw new InvalidOperationException("git worktree add failed: no space");
            Directory.CreateDirectory(Path.Combine(path, ".git"));
            Created.Add(itemId);
            return Task.FromResult<BacklogWorktree?>(planned);
        }

        public Task<string> CleanupAsync(BacklogWorktree worktree, CancellationToken ct)
        {
            lock (CleanedUp) CleanedUp.Add(worktree.Path);
            return Task.FromResult(CleanupState);
        }
    }

    /// <summary>One item, a moment after the one before it: added in the same instant, two would start in the order of their random ids.</summary>
    private BacklogItem Add(BacklogService s, string project, string prompt = "do it", string priority = BacklogPriority.Normal)
    {
        _time.Advance(TimeSpan.FromMilliseconds(1));
        return s.Add(new BacklogService.AddRequest(project, project.ToUpperInvariant(), BacklogAgents.Claude, prompt, null, null, priority, null, null, null)).Item!;
    }

    private sealed class FakeCapacity : IBacklogCapacity
    {
        public string State = BacklogRoom.Free;
        public readonly List<string> Bound = [];
        public readonly List<string> Released = [];
        public string Name => "fake";
        public BacklogRoom Check(BacklogItem item) => new(State, State == BacklogRoom.Full ? "2 of 2 slots busy" : null);
        /// <summary>What happens on the host while room is booked.</summary>
        public Action? Acquiring;
        /// <summary>The place in line, when booking is not answered at once.</summary>
        public Task<IBacklogGrant?>? Room;
        public Task<IBacklogGrant?> AcquireAsync(BacklogItem item, CancellationToken ct)
        {
            Acquiring?.Invoke();
            if (Room is { } room) return room.WaitAsync(ct);
            return Task.FromResult<IBacklogGrant?>(new Grant(this));
        }

        public IBacklogGrant NewGrant() => new Grant(this);

        private sealed class Grant(FakeCapacity owner) : IBacklogGrant
        {
            public void Bind(string processId) => owner.Bound.Add(processId);
            public void Release(string why) => owner.Released.Add(why);
        }
    }

    [Fact]
    public async Task Admission_starts_nothing_while_the_capacity_provider_says_full_and_starts_when_room_frees()
    {
        var capacity = new FakeCapacity { State = BacklogRoom.Full };
        var s = NewService();
        s.Capacity = capacity;
        var item = Add(s, "a");

        await s.TickAsync(CancellationToken.None);
        Assert.Empty(_started);
        Assert.Equal((BacklogWaits.Capacity, "2 of 2 slots busy"), s.WaitOf(s.Store.Get(item.Id)!));

        capacity.State = BacklogRoom.Free;
        await s.TickAsync(CancellationToken.None);
        var running = s.Store.Get(item.Id)!;
        Assert.Equal(BacklogStates.Running, running.State);
        Assert.Equal("p-" + item.Id, running.ProcessId);
        Assert.Equal(["p-" + item.Id], capacity.Bound);
    }

    private BacklogAgentFacts Done(int idleMinutes = 0) => new("ready", OwnWord: true, TurnEnded: true, WakeUps: 0, Asked: false,
        IdleSince: _time.GetUtcNow().UtcDateTime.AddMinutes(-idleMinutes));

    [Fact]
    public async Task An_agent_that_is_done_gives_its_slot_up_after_the_grace_and_keeps_its_terminal()
    {
        var s = NewService(maxRunning: 1);
        var facts = new Dictionary<string, BacklogAgentFacts?>();
        s.FactsOf = facts.GetValueOrDefault;
        var changed = new List<string>();
        s.Changed = i => changed.Add(i.Id);
        var states = 0;
        s.StateChanged = () => states++;
        var first = Add(s, "a");
        var second = Add(s, "b");
        await s.TickAsync(CancellationToken.None);

        facts["p-" + first.Id] = Done(idleMinutes: 60);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([first.Id], _started); // done, but only just seen: a follow-up may come
        Assert.Null(s.SlotOf(s.Store.Get(first.Id)!)!.Text);

        changed.Clear();
        states = 0;
        _time.Advance(BacklogService.IdleGrace);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([first.Id, second.Id], _started);
        var done = s.Store.Get(first.Id)!;
        Assert.Equal(BacklogStates.Running, done.State);
        Assert.Contains("p-" + first.Id, _live);
        Assert.Equal(BacklogSlot.FinishedText, s.SlotOf(done)!.Text);
        Assert.Equal((1, 1), (s.RunningCount, s.FinishedWaitingCount));
        Assert.Contains(first.Id, changed);
        Assert.True(states > 0);
    }

    /// <summary>Booking room takes a while; a finished agent the user prompts meanwhile has its slot back, and the start waits.</summary>
    [Fact]
    public async Task A_slot_that_goes_back_to_its_agent_while_the_next_one_starts_is_not_used_twice()
    {
        var s = NewService(maxRunning: 1);
        var facts = new Dictionary<string, BacklogAgentFacts?>();
        s.FactsOf = facts.GetValueOrDefault;
        var first = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        facts["p-" + first.Id] = Done();
        await s.TickAsync(CancellationToken.None);
        _time.Advance(BacklogService.IdleGrace);
        var second = Add(s, "b");
        var capacity = new FakeCapacity { Acquiring = () => facts.Remove("p-" + first.Id) };
        s.Capacity = capacity;
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([first.Id], _started);
        var waiting = s.Store.Get(second.Id)!;
        Assert.Equal((BacklogStates.Queued, 0), (waiting.State, waiting.Attempts));
        Assert.Single(capacity.Released);
        Assert.Equal(1, s.RunningCount);

        capacity.Acquiring = null;
        s.OnExited("p-" + first.Id, 0);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([first.Id, second.Id], _started);
    }

    [Fact]
    public async Task Subscribers_are_told_when_a_count_changes_and_only_then()
    {
        var s = NewService(maxRunning: 1);
        var facts = new Dictionary<string, BacklogAgentFacts?>();
        s.FactsOf = facts.GetValueOrDefault;
        var states = 0;
        s.StateChanged = () => Interlocked.Increment(ref states);
        async Task<int> ToldAsync()
        {
            Volatile.Write(ref states, 0);
            await s.TickAsync(CancellationToken.None);
            return Volatile.Read(ref states);
        }
        var item = Add(s, "a");
        Assert.True(await ToldAsync() > 0); // it runs
        Assert.Equal(0, await ToldAsync());
        facts["p-" + item.Id] = Done();
        Assert.Equal(0, await ToldAsync()); // at rest, still holding its slot
        _time.Advance(BacklogService.IdleGrace);
        Assert.True(await ToldAsync() > 0); // finished
        Assert.Equal(0, await ToldAsync());
        facts.Remove("p-" + item.Id);
        Assert.True(await ToldAsync() > 0); // it works again
        Assert.Equal(0, await ToldAsync());
    }

    [Fact]
    public async Task A_finished_agent_that_works_again_counts_again_and_nothing_running_is_stopped()
    {
        var s = NewService(maxRunning: 1);
        var facts = new Dictionary<string, BacklogAgentFacts?>();
        s.FactsOf = facts.GetValueOrDefault;
        var items = new[] { Add(s, "a"), Add(s, "b"), Add(s, "c") };
        await s.TickAsync(CancellationToken.None);
        facts["p-" + items[0].Id] = Done();
        await s.TickAsync(CancellationToken.None);
        _time.Advance(BacklogService.IdleGrace);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(2, _started.Count);

        facts["p-" + items[0].Id] = new BacklogAgentFacts("working", OwnWord: true);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal((2, 0), (s.RunningCount, s.FinishedWaitingCount));
        Assert.All(items[..2], i => Assert.Equal(BacklogStates.Running, s.Store.Get(i.Id)!.State));

        // One of the two over the cap ends: still no room for the third.
        s.OnExited("p-" + items[1].Id, 0);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Queued, s.Store.Get(items[2].Id)!.State);
    }

    /// <summary>At rest since now, its job on another machine; the host is quiet.</summary>
    private BacklogAgentFacts Away() => new("working", InBackground: true, OwnWord: true, TurnEnded: true, WakeUps: 0, Asked: false,
        IdleSince: _time.GetUtcNow().UtcDateTime, Behind: true, QuietSince: _time.GetUtcNow().UtcDateTime, WaitsFor: "“suite”");

    [Fact]
    public async Task Agents_that_wait_for_other_machines_let_the_queue_go_on_and_all_count_again_when_they_go_on_at_once()
    {
        var s = NewService(maxRunning: 2);
        var facts = new Dictionary<string, BacklogAgentFacts?>();
        s.FactsOf = facts.GetValueOrDefault;
        var items = new[] { Add(s, "a"), Add(s, "b"), Add(s, "c"), Add(s, "d"), Add(s, "e") };
        await s.TickAsync(CancellationToken.None);
        facts["p-" + items[0].Id] = Away();
        facts["p-" + items[1].Id] = Away();
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(2, _started.Count);

        _time.Advance(BacklogSlot.QuietGrace);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(4, _started.Count);
        Assert.Equal((2, 0), (s.RunningCount, s.FinishedWaitingCount)); // they wait, they are not finished
        Assert.Empty(s.Store.Runs());

        // Both go on: four count where two may, nothing is stopped, and nothing starts until the count is under the cap.
        facts.Clear();
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(4, s.RunningCount);
        Assert.All(items[..4], i => Assert.Equal(BacklogStates.Running, s.Store.Get(i.Id)!.State));
        s.OnExited("p-" + items[2].Id, 0);
        s.OnExited("p-" + items[3].Id, 0);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Queued, s.Store.Get(items[4].Id)!.State);
        s.OnExited("p-" + items[0].Id, 0);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, s.Store.Get(items[4].Id)!.State);
    }

    [Fact]
    public async Task A_job_that_never_ends_holds_no_slot_nor_after_a_restart_unless_its_agent_went_on()
    {
        var facts = new Dictionary<string, BacklogAgentFacts?>();
        var s = NewService(Db, maxRunning: 1);
        s.FactsOf = facts.GetValueOrDefault;
        var first = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        facts["p-" + first.Id] = Away();
        await s.TickAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromHours(12));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(0, s.RunningCount);
        Assert.Equal("it waits for “suite”; its slot is free", s.SlotOf(s.Store.Get(first.Id)!)!.Text);

        var next = NewService(Db, maxRunning: 1, instance: "daemon-2");
        next.FactsOf = facts.GetValueOrDefault;
        var second = Add(next, "b");
        Assert.Equal(0, next.RunningCount);
        await next.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, next.Store.Get(first.Id)!.State);
        Assert.Equal(BacklogStates.Running, next.Store.Get(second.Id)!.State);
        Assert.Equal(1, next.RunningCount);

        // It goes on while no session server runs, and one that cannot read it does not take it for idle either.
        facts["p-" + first.Id] = new("working", OwnWord: true);
        var third = NewService(Db, maxRunning: 1, instance: "daemon-3");
        third.FactsOf = facts.GetValueOrDefault;
        await third.TickAsync(CancellationToken.None);
        Assert.Equal(2, third.RunningCount);
        facts["p-" + first.Id] = Away();
        await third.TickAsync(CancellationToken.None);
        facts.Clear();
        var fourth = NewService(Db, maxRunning: 1, instance: "daemon-4");
        await fourth.TickAsync(CancellationToken.None);
        Assert.Equal(2, fourth.RunningCount);
    }

    /// <summary>After a crash a terminal that did not answer is taken over later: its agent holds a slot until then, and no longer.</summary>
    [Fact]
    public async Task A_terminal_taken_over_late_finds_its_slot_as_it_was()
    {
        var s = NewService(Db, maxRunning: 1);
        var item = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        var away = Away();
        s.FactsOf = _ => away;
        await s.TickAsync(CancellationToken.None);
        _time.Advance(BacklogSlot.QuietGrace);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(0, s.RunningCount);

        _live.Clear();
        var next = NewService(Db, maxRunning: 1, instance: "daemon-2");
        next.FactsOf = pid => _live.Contains(pid) ? away : null;
        await next.TickAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Running, 1), (next.Store.Get(item.Id)!.State, next.RunningCount));
        _live.Add("p-" + item.Id);
        await next.TickAsync(CancellationToken.None);
        Assert.Equal(0, next.RunningCount);
    }

    /// <summary>A build from before the slots were kept took the terminals over: what is kept is of a rest it knew nothing of.</summary>
    [Fact]
    public async Task A_slot_kept_before_an_older_build_ran_says_nothing()
    {
        var s = NewService(Db, maxRunning: 1);
        var item = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        var away = Away();
        s.FactsOf = _ => away;
        await s.TickAsync(CancellationToken.None);
        _time.Advance(BacklogSlot.QuietGrace);
        await s.TickAsync(CancellationToken.None);
        Assert.True(s.SlotOf(s.Store.Get(item.Id)!) is { Free: true });

        s.Store.Put(s.Store.Get(item.Id)! with { DaemonInstanceId = "older-build" });
        Assert.Null(new BacklogStore(Db).RestOf(s.Store.Get(item.Id)!));
    }

    [Fact]
    public async Task A_restart_within_the_grace_goes_on_counting_from_when_the_agent_came_to_rest()
    {
        var asks = new BacklogAgentFacts("ready", OwnWord: true, TurnEnded: true, WakeUps: 0, Asked: true, IdleSince: _time.GetUtcNow().UtcDateTime);
        var s = NewService(Db, maxRunning: 1);
        var item = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        s.FactsOf = _ => asks;
        await s.TickAsync(CancellationToken.None);
        for (var daemon = 2; daemon <= 4; daemon++)
        {
            _time.Advance(BacklogSlot.AnswerGrace / 3);
            s = NewService(Db, maxRunning: 1, instance: "daemon-" + daemon);
            s.FactsOf = _ => asks;
            await s.TickAsync(CancellationToken.None);
            Assert.Equal(daemon < 4 ? 1 : 0, s.RunningCount);
        }

        // Another terminal of the same item: nothing is known of its agent.
        s.Store.Put(s.Store.Get(item.Id)! with { ProcessId = "p-again" });
        Assert.Equal(1, s.RunningCount);
    }

    /// <summary>After /clear an agent says nothing of its turn, and a daemon that takes over has not seen it rest. With its work on main it holds nobody up.</summary>
    [Theory]
    [InlineData(BacklogLanding.Landed)]
    [InlineData(BacklogLanding.GivenUp)]
    [InlineData(null)]
    public async Task An_agent_that_never_says_how_its_turn_ended_holds_a_slot_only_while_its_work_is_open(string? landing)
    {
        var facts = new Dictionary<string, BacklogAgentFacts?>();
        var s = NewService(Db, maxRunning: 1);
        s.FactsOf = facts.GetValueOrDefault;
        var first = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        facts["p-" + first.Id] = new("ready", OwnWord: true);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(1, s.RunningCount);
        s.Store.Put(s.Store.Get(first.Id)! with { Landing = landing });

        var next = NewService(Db, maxRunning: 1, instance: "daemon-2");
        next.FactsOf = facts.GetValueOrDefault;
        var second = Add(next, "b");
        await next.TickAsync(CancellationToken.None);
        Assert.Equal((landing is not null, 1), (next.Store.Get(second.Id)!.State == BacklogStates.Running, next.RunningCount));

        // A file changed by hand: the look at git takes its work back, and nothing the agent says is new.
        next.Store.Put(next.Store.Get(first.Id)! with { Landing = null });
        Assert.Equal(landing is null ? 1 : 2, next.RunningCount);
        await next.TickAsync(CancellationToken.None);
        Assert.Equal(landing is null ? 1 : 2, next.RunningCount);
        next.Store.Put(next.Store.Get(first.Id)! with { Landing = landing });

        facts["p-" + first.Id] = new("working", OwnWord: true);
        await next.TickAsync(CancellationToken.None);
        Assert.Equal((null, landing is null ? 1 : 2), (next.Store.Get(first.Id)!.Landing, next.RunningCount));
        facts["p-" + first.Id] = new("ready", OwnWord: true);
        await next.TickAsync(CancellationToken.None);
        Assert.Equal(landing is null ? 1 : 2, next.RunningCount); // its work is open again, and it says nothing
    }

    /// <summary>A list read during a start that then goes back said "one runs"; whoever read it is told it does not.</summary>
    [Fact]
    public async Task Counts_read_during_a_start_that_goes_back_are_told_again()
    {
        var s = NewService(maxRunning: 1);
        var states = 0;
        s.StateChanged = () => Interlocked.Increment(ref states);
        s.Capacity = new FakeCapacity { Acquiring = () => Assert.Equal((1, 0), s.CountsForReply()) };
        _startResult = _ => BacklogStartResult.Failed("no terminal", final: true);
        Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        Assert.Empty(_live);
        Assert.Equal((0, 0), s.CountsForReply());
        Assert.True(Volatile.Read(ref states) > 0);
    }

    [Fact]
    public async Task Work_between_two_reads_starts_the_grace_again()
    {
        var s = NewService(maxRunning: 1);
        var facts = new Dictionary<string, BacklogAgentFacts?>();
        s.FactsOf = facts.GetValueOrDefault;
        var first = Add(s, "a");
        Add(s, "b");
        await s.TickAsync(CancellationToken.None);
        facts["p-" + first.Id] = Done();
        await s.TickAsync(CancellationToken.None);

        _time.Advance(BacklogService.IdleGrace);
        facts["p-" + first.Id] = Done(); // a whole turn since the last read
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([first.Id], _started);
        _time.Advance(BacklogService.IdleGrace);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(2, _started.Count);
    }

    [Fact]
    public async Task An_idle_agent_that_may_not_be_finished_keeps_its_slot_and_the_queue_names_it_and_since_when()
    {
        var s = NewService(maxRunning: 1);
        _time.SetLocalTimeZone(TimeZoneInfo.Utc);
        var facts = new Dictionary<string, BacklogAgentFacts?>();
        s.FactsOf = facts.GetValueOrDefault;
        var changed = new List<string>();
        var first = Add(s, "a", "Port the parser");
        var second = Add(s, "b");
        await s.TickAsync(CancellationToken.None);
        s.Changed = i => changed.Add(i.Id);
        facts["p-" + first.Id] = new BacklogAgentFacts("ready");
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(new HashSet<string> { first.Id, second.Id }, changed.ToHashSet());

        changed.Clear();
        _time.Advance(TimeSpan.FromHours(30));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([first.Id], _started);
        Assert.Empty(changed); // the text names a time, not an age: nothing new to tell
        Assert.Equal((BacklogWaits.RunningCap,
                "1 of 1 backlog agents running; “Port the parser” idle since Tue 14:30: only its screen says that its turn is over"),
            s.WaitOf(s.Store.Get(second.Id)!));
        Assert.Equal((1, 0), (s.RunningCount, s.FinishedWaitingCount));
    }

    [Fact]
    public async Task An_agent_whose_state_cannot_be_read_keeps_its_slot()
    {
        var s = NewService(maxRunning: 1);
        var first = Add(s, "a");
        Add(s, "b");
        await s.TickAsync(CancellationToken.None);
        s.FactsOf = _ => throw new InvalidOperationException("no screen");
        await s.TickAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromHours(1));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([first.Id], _started);
    }

    [Fact]
    public async Task Admission_never_runs_more_than_the_running_cap_and_an_exit_frees_a_place()
    {
        var s = NewService(maxRunning: 2);
        var items = new[] { Add(s, "a"), Add(s, "a"), Add(s, "a") };

        await s.TickAsync(CancellationToken.None);
        Assert.Equal(2, _started.Count);
        var third = s.Store.Get(items[2].Id)!;
        Assert.Equal(BacklogStates.Queued, third.State);
        Assert.Equal(BacklogWaits.RunningCap, s.WaitOf(third).Wait);

        s.OnExited("p-" + items[0].Id, 0);
        var finished = s.Store.Get(items[0].Id)!;
        Assert.Equal(BacklogStates.Finished, finished.State);
        Assert.Equal(0, finished.ExitCode);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, s.Store.Get(items[2].Id)!.State);
    }

    [Fact]
    public async Task A_global_pause_blocks_every_start_and_resume_lets_them_go_while_running_agents_are_untouched()
    {
        var s = NewService(maxRunning: 5);
        var first = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, s.Store.Get(first.Id)!.State);

        s.SetPaused(null, true);
        var second = Add(s, "b");
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Queued, s.Store.Get(second.Id)!.State);
        Assert.Equal(BacklogWaits.Paused, s.WaitOf(s.Store.Get(second.Id)!).Wait);
        Assert.Equal(BacklogStates.Running, s.Store.Get(first.Id)!.State);

        s.SetPaused(null, false);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, s.Store.Get(second.Id)!.State);
    }

    /// <summary>A start waits for room, its tracker and its worktree; a pause confirmed meanwhile was followed by the agent's start.</summary>
    [Theory]
    [InlineData(null, BacklogWaits.Paused)]
    [InlineData("a", BacklogWaits.ProjectPaused)]
    public async Task A_pause_while_an_item_waits_for_room_keeps_it_from_starting(string? project, string wait)
    {
        var room = new TaskCompletionSource<IBacklogGrant?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var capacity = new FakeCapacity { Room = room.Task };
        var claims = 0;
        var s = NewService();
        s.Capacity = capacity;
        s.Claim = (_, _) => { claims++; return Task.FromResult(BacklogClaim.None); };
        var item = Add(s, "a");
        var tick = s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Starting, s.Store.Get(item.Id)!.State);

        Assert.Equal(BacklogService.Outcome.Done, s.SetPaused(project, true));
        var other = Add(s, "b");
        capacity.Room = null;
        room.SetResult(capacity.NewGrant());
        await tick.WaitAsync(TestTimeouts.Hang);

        Assert.DoesNotContain(item.Id, _started);
        Assert.Equal(project is not null, _started.Contains(other.Id)); // the other project goes on
        Assert.Equal(project is null ? 0 : 1, claims);
        Assert.Contains("backlog-start-failed", capacity.Released);
        var queued = s.Store.Get(item.Id)!;
        Assert.Equal((BacklogStates.Queued, item.Attempts), (queued.State, queued.Attempts));
        Assert.Equal(wait, s.WaitOf(queued).Wait);

        s.SetPaused(project, false);
        await s.TickAsync(CancellationToken.None);
        Assert.Contains(item.Id, _started);
    }

    [Fact]
    public async Task A_wait_for_room_that_ends_in_vain_under_a_pause_is_no_failed_try()
    {
        var room = new TaskCompletionSource<IBacklogGrant?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var s = NewService();
        s.Capacity = new FakeCapacity { Room = room.Task };
        var item = Add(s, "a");
        var tick = s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogService.Outcome.Done, s.SetPaused(null, true));
        room.SetCanceled(); // as AcquireTimeout does
        await tick.WaitAsync(TestTimeouts.Hang);
        var queued = s.Store.Get(item.Id)!;
        Assert.Equal((BacklogStates.Queued, item.Attempts), (queued.State, queued.Attempts));
        Assert.Equal(BacklogWaits.Paused, s.WaitOf(queued).Wait);
    }

    [Fact]
    public async Task An_item_that_gets_no_room_in_time_goes_on_waiting_for_it_however_often()
    {
        var s = NewService();
        var item = Add(s, "a");
        for (var i = 0; i < BacklogService.MaxAttempts + 1; i++)
        {
            var room = new TaskCompletionSource<IBacklogGrant?>(TaskCreationOptions.RunContinuationsAsynchronously);
            s.Capacity = new FakeCapacity { Room = room.Task };
            var tick = s.TickAsync(CancellationToken.None);
            room.SetCanceled(); // as AcquireTimeout does
            await tick.WaitAsync(TestTimeouts.Hang);
            var queued = s.Store.Get(item.Id)!;
            Assert.Equal((BacklogStates.Queued, item.Attempts, (DateTime?)null), (queued.State, queued.Attempts, queued.NotBefore));
            Assert.Equal(BacklogWaits.Capacity, s.WaitOf(queued).Wait);
        }
        Assert.Empty(_started);

        s.Capacity = new FakeCapacity();
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([item.Id], _started);
    }

    [Fact]
    public async Task A_pause_while_the_tracker_is_asked_keeps_the_item_from_starting_and_gives_its_task_back()
    {
        var s = NewService();
        var ended = new List<bool>();
        s.LeaseEnded = (_, ok, _) => ended.Add(ok);
        s.Claim = (_, _) =>
        {
            s.SetPaused(null, true);
            return Task.FromResult(new BacklogClaim(new BacklogLease("me", null, null, 60, _time.GetUtcNow().UtcDateTime, null, BacklogLease.Held)));
        };
        var item = Add(s, "a");
        await s.TickAsync(CancellationToken.None);

        Assert.Empty(_started);
        Assert.Equal([false], ended);
        Assert.Equal((BacklogStates.Queued, item.Attempts), (s.Store.Get(item.Id)!.State, s.Store.Get(item.Id)!.Attempts));
    }

    [Fact]
    public async Task A_project_pause_holds_that_project_only()
    {
        var s = NewService(maxRunning: 5);
        var a = Add(s, "a");
        var b = Add(s, "b");
        s.SetPaused("a", true);

        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Queued, s.Store.Get(a.Id)!.State);
        Assert.Equal(BacklogWaits.ProjectPaused, s.WaitOf(s.Store.Get(a.Id)!).Wait);
        Assert.Equal(BacklogStates.Running, s.Store.Get(b.Id)!.State);

        s.SetPaused("a", false);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, s.Store.Get(a.Id)!.State);
    }

    [Fact]
    public async Task A_failed_start_returns_to_the_queue_with_its_reason_and_fails_after_the_last_attempt()
    {
        var s = NewService();
        _startResult = _ => BacklogStartResult.Failed("spawn-failed: IOException");
        var item = Add(s, "a");

        await s.TickAsync(CancellationToken.None);
        var once = s.Store.Get(item.Id)!;
        Assert.Equal(BacklogStates.Queued, once.State);
        Assert.Equal("spawn-failed: IOException", once.Reason);
        Assert.Equal(1, once.Attempts);
        Assert.Equal(BacklogWaits.RetryLater, s.WaitOf(once).Wait);

        // Held back until the backoff passes: a tick now starts nothing.
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(1, s.Store.Get(item.Id)!.Attempts);

        for (var n = 2; n <= BacklogService.MaxAttempts; n++)
        {
            _time.Advance(BacklogService.RetryBackoff * n);
            await s.TickAsync(CancellationToken.None);
        }
        var failed = s.Store.Get(item.Id)!;
        Assert.Equal(BacklogStates.Failed, failed.State);
        Assert.Equal(BacklogService.MaxAttempts, failed.Attempts);

        _startResult = null;
        Assert.Equal(BacklogService.Outcome.Done, s.Retry(item.Id).Outcome);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, s.Store.Get(item.Id)!.State);
    }

    [Fact]
    public async Task A_start_that_could_not_be_tried_stays_queued_without_counting_an_attempt()
    {
        var s = NewService();
        _startResult = _ => BacklogStartResult.Waiting(BacklogWaits.NoSession, "Waiting for a session on this host");
        var item = Add(s, "a");

        await s.TickAsync(CancellationToken.None);
        var queued = s.Store.Get(item.Id)!;
        Assert.Equal(BacklogStates.Queued, queued.State);
        Assert.Equal(0, queued.Attempts);
        Assert.Equal(BacklogWaits.NoSession, s.WaitOf(queued).Wait);
    }

    [Fact]
    public async Task A_start_that_can_never_work_fails_at_once_and_releases_its_booking()
    {
        var capacity = new FakeCapacity();
        var s = NewService();
        s.Capacity = capacity;
        _startResult = _ => BacklogStartResult.Failed("no-folder: the project has no folder on this host", final: true);
        var item = Add(s, "a");

        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Failed, s.Store.Get(item.Id)!.State);
        Assert.Equal(["backlog-start-failed"], capacity.Released);
    }

    [Fact]
    public async Task Projects_take_turns_so_a_long_queue_cannot_starve_a_short_one()
    {
        var s = NewService(maxRunning: 1);
        var a1 = Add(s, "a");
        Add(s, "a");
        Add(s, "a");
        _time.Advance(TimeSpan.FromSeconds(1));
        var b1 = Add(s, "b");

        await s.TickAsync(CancellationToken.None);
        Assert.Equal([a1.Id], _started);
        s.OnExited("p-" + a1.Id, 0);
        _time.Advance(TimeSpan.FromSeconds(1));
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([a1.Id, b1.Id], _started);
    }

    [Fact]
    public async Task Priority_outranks_order_and_reorder_moves_an_item_ahead()
    {
        var s = NewService(maxRunning: 1);
        var low = Add(s, "a", priority: BacklogPriority.Low);
        var normal = Add(s, "a");
        var urgent = Add(s, "a", priority: BacklogPriority.Urgent);
        Assert.Equal([urgent.Id, normal.Id, low.Id], BacklogOrder.WithinProject(s.List()).Select(i => i.Id));

        var (outcome, moved, undo) = s.Reorder(new(low.Id, BeforeId: urgent.Id, Position: null));
        Assert.Equal(BacklogService.Outcome.Done, outcome);
        Assert.Equal(BacklogPriority.Urgent, moved!.Priority);
        Assert.Equal([low.Id, urgent.Id, normal.Id], BacklogOrder.WithinProject(s.List()).Select(i => i.Id));

        s.Reorder(undo!);
        Assert.Equal(low.Priority, s.List().Single(i => i.Id == low.Id).Priority);
        Assert.Equal([urgent.Id, normal.Id, low.Id], BacklogOrder.WithinProject(s.List()).Select(i => i.Id));

        // What happens to the neighbours meanwhile does not change where an undo puts it.
        undo = s.Reorder(new(normal.Id, urgent.Id, null)).Undo;
        s.Update(low.Id, BacklogPriority.Urgent, null, null);
        var added = Add(s, "a");
        s.Remove(urgent.Id);
        s.Reorder(undo!);
        Assert.Equal([low.Id, normal.Id, added.Id], BacklogOrder.WithinProject(s.List()).Select(i => i.Id));
        Assert.Equal(normal.Rank, s.List().Single(i => i.Id == normal.Id).Rank);

        await s.TickAsync(CancellationToken.None);
        Assert.Equal([low.Id], _started);
        Assert.Equal(BacklogService.Outcome.NotQueued, s.Reorder(new(low.Id, null, "top")).Outcome);
    }

    [Fact]
    public void An_undo_leaves_a_later_move_by_somebody_else_as_it_is()
    {
        var s = NewService(maxRunning: 1);
        var first = Add(s, "a");
        var second = Add(s, "a");
        var third = Add(s, "a");
        var undo = s.Reorder(new(third.Id, first.Id, null)).Undo!;
        s.Reorder(new(third.Id, second.Id, null));

        Assert.Equal(BacklogService.Outcome.Changed, s.Plan(undo).Outcome);
        Assert.Equal(BacklogService.Outcome.Changed, s.Reorder(undo).Outcome);
        Assert.Equal([first.Id, third.Id, second.Id], BacklogOrder.WithinProject(s.List()).Select(i => i.Id));

        undo = s.Reorder(new(third.Id, first.Id, null)).Undo!;
        s.Update(third.Id, BacklogPriority.Low, null, null);
        Assert.Equal(BacklogService.Outcome.Changed, s.Reorder(undo).Outcome);
        Assert.Equal(BacklogPriority.Low, s.List().Single(i => i.Id == third.Id).Priority);
    }

    [Fact]
    public void A_move_is_refused_once_the_queue_it_was_previewed_on_has_changed()
    {
        var s = NewService(maxRunning: 1);
        var low = Add(s, "a", priority: BacklogPriority.Low);
        var normal = Add(s, "a");
        var seen = BacklogOrder.Token(s.Plan(new(low.Id, normal.Id, null)).Input!.Items);
        s.Update(normal.Id, BacklogPriority.Urgent, null, null);

        Assert.Equal(BacklogService.Outcome.Changed, s.Reorder(new(low.Id, normal.Id, null, Order: seen)).Outcome);
        Assert.Equal(BacklogPriority.Low, s.List().Single(i => i.Id == low.Id).Priority);
        Assert.Equal(BacklogService.Outcome.Done, s.Reorder(new(low.Id, normal.Id, null, Order: BacklogOrder.Token(s.List()))).Outcome);
    }

    [Fact]
    public async Task A_run_is_measured_once_when_its_place_comes_free_with_the_time_it_waited()
    {
        var facts = new Dictionary<string, BacklogAgentFacts>();
        var s = NewService(Db, maxRunning: 1);
        s.FactsOf = facts.GetValueOrDefault;
        var item = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        var started = s.List().Single().StartedAt!.Value;
        var pid = "p-" + item.Id;

        _time.Advance(TimeSpan.FromMinutes(10));
        facts[pid] = new BacklogAgentFacts("needs-input");
        await s.TickAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(7));
        facts[pid] = new BacklogAgentFacts("working");
        await s.TickAsync(CancellationToken.None);
        Assert.Empty(s.Store.Runs());

        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(item.Id, BacklogLanding.Landed, "p-" + item.Id));
        s.OnExited(pid, 0);
        s.OnExited(pid, 0);
        var run = Assert.Single(s.Store.Runs());
        Assert.Equal((item.Id, started, 22 * 60d, 7 * 60d), (run.ItemId, run.StartedAt, run.HeldSeconds, run.WaitedSeconds!.Value));
        Assert.Equal(run, Assert.Single(new BacklogStore(Db).Runs()));
    }

    [Fact]
    public async Task A_run_ends_when_its_place_could_be_given_up_and_the_next_daemon_does_not_measure_it_again()
    {
        var done = new BacklogAgentFacts("ready", OwnWord: true, TurnEnded: true, WakeUps: 0, Asked: false);
        var s = NewService(Db, maxRunning: 1);
        var facts = new BacklogAgentFacts("working");
        s.FactsOf = _ => facts;
        var item = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        var started = s.List().Single().StartedAt!.Value;
        _time.Advance(TimeSpan.FromMinutes(10));
        facts = done with { IdleSince = started.AddMinutes(10) };
        await s.TickAsync(CancellationToken.None);
        _time.Advance(BacklogService.IdleGrace + TimeSpan.FromSeconds(3));
        await s.TickAsync(CancellationToken.None);
        var run = Assert.Single(s.Store.Runs());
        Assert.Equal((TimeSpan.FromMinutes(10) + BacklogService.IdleGrace).TotalSeconds, run.HeldSeconds);

        // Taken over an hour later, with the terminal still open: its place is free again after the grace, and it exits.
        _time.Advance(TimeSpan.FromHours(1));
        var next = NewService(Db, maxRunning: 1, instance: "daemon-2");
        next.FactsOf = _ => facts;
        await next.TickAsync(CancellationToken.None);
        _time.Advance(BacklogService.IdleGrace + TimeSpan.FromSeconds(3));
        await next.TickAsync(CancellationToken.None);
        next.OnExited("p-" + item.Id, 0);
        Assert.Equal(run, Assert.Single(next.Store.Runs()));
        Assert.Equal(run, Assert.Single(new BacklogStore(Db).Runs()));
    }

    [Fact]
    public async Task A_run_that_failed_measures_nothing()
    {
        var s = NewService(maxRunning: 1);
        var item = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(3));
        s.OnExited("p-" + item.Id, 1);
        Assert.Empty(s.Store.Runs());
    }

    [Fact]
    public void The_store_keeps_the_newest_runs_only()
    {
        var store = new BacklogStore(Db);
        var at = _time.GetUtcNow().UtcDateTime;
        for (var i = 0; i < BacklogStore.MaxRuns + 2; i++) store.AddRun(new BacklogRun("bl_" + i, "a", "claude", at.AddMinutes(i), at.AddMinutes(i + 1)));
        foreach (var runs in new[] { store.Runs(), new BacklogStore(Db).Runs() })
            Assert.Equal((BacklogStore.MaxRuns, "bl_2"), (runs.Count, runs[0].ItemId));
    }

    [Fact]
    public async Task Trying_a_move_changes_nothing()
    {
        var s = NewService(maxRunning: 1);
        var (a, b) = (Add(s, "a"), Add(s, "a"));
        var (outcome, _, now, moved) = s.Plan(new(b.Id, a.Id, null));
        Assert.Equal(BacklogService.Outcome.Done, outcome);
        Assert.Equal([a.Id, b.Id], now!.Select(p => p.Item.Id));
        Assert.Equal([b.Id, a.Id], moved!.Select(p => p.Item.Id));
        Assert.Equal([a.Id, b.Id], BacklogOrder.WithinProject(s.List()).Select(i => i.Id));

        Assert.Equal(BacklogService.Outcome.NotFound, s.Plan(new(b.Id, "bl_gone", null)).Outcome);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogService.Outcome.NotQueued, s.Plan(new(a.Id, null, "top")).Outcome);
    }

    [Fact]
    public void Removing_a_starting_item_is_refused_and_a_queued_one_goes()
    {
        var s = NewService();
        var item = Add(s, "a");
        s.Store.Put(s.Store.Get(item.Id)! with { State = BacklogStates.Starting });
        Assert.Equal(BacklogService.Outcome.Busy, s.Remove(item.Id));
        s.Store.Put(s.Store.Get(item.Id)! with { State = BacklogStates.Queued });
        Assert.Equal(BacklogService.Outcome.Done, s.Remove(item.Id));
        Assert.Null(s.Store.Get(item.Id));
        Assert.Equal(BacklogService.Outcome.NotFound, s.Remove(item.Id));
    }

    [Fact]
    public void A_project_with_another_key_takes_its_items_sources_runs_and_pause_along()
    {
        var service = NewService(Db);
        var waits = Add(service, "old");
        var there = Add(service, "new");
        var source = service.AddSource(_ => new BacklogSourceConfig { Id = "s", Kind = "worktrack", Project = "old", ProjectName = "OLD", CreatedAt = _time.GetUtcNow().UtcDateTime })!;
        service.Store.AddRun(new BacklogRun(waits.Id, "old", "claude", _time.GetUtcNow().UtcDateTime.AddHours(-1), _time.GetUtcNow().UtcDateTime));
        service.SetPaused("old", true);
        List<string> changed = [];
        service.Changed = i => changed.Add(i.Id);

        service.MoveProject("old", "new", "New");
        service.MoveProject("old", "new", "New");

        Assert.Equal([waits.Id], changed);
        foreach (var store in new[] { service.Store, new BacklogStore(Db) })
        {
            Assert.All(store.List(), i => Assert.Equal("new", i.Project));
            Assert.Equal(("New", there.ProjectName), (store.Get(waits.Id)!.ProjectName, store.Get(there.Id)!.ProjectName));
            Assert.Equal(("new", "New"), (store.Source(source.Id)!.Project, store.Source(source.Id)!.ProjectName));
            Assert.Equal("new", Assert.Single(store.Runs()).Project);
            // It waited because its project was paused: moving starts nothing.
            Assert.Equal(["new"], store.Pause.Projects);
        }
    }

    [Fact]
    public void The_pause_of_an_old_key_nothing_waits_under_does_not_stop_the_project_in_use()
    {
        var service = NewService();
        Add(service, "new");
        service.SetPaused("old", true);
        service.MoveProject("old", "new", "New");
        Assert.Empty(service.Pause.Projects);

        service.SetPaused("older", true);
        service.MoveProject("older", "unused", "Unused");
        Assert.Equal(["unused"], service.Pause.Projects);
    }

    [Fact]
    public async Task A_pause_holds_an_item_that_waits_for_room_while_its_project_gets_another_key()
    {
        var service = NewService();
        Add(service, "new");
        await service.TickAsync(CancellationToken.None);
        _started.Clear();
        var room = new TaskCompletionSource<IBacklogGrant?>();
        var asked = new TaskCompletionSource();
        service.Capacity = new FakeCapacity { Room = room.Task, Acquiring = asked.SetResult };
        var item = Add(service, "old");
        var tick = service.TickAsync(CancellationToken.None);
        await asked.Task.WaitAsync(TestTimeouts.Hang);
        service.SetPaused("old", true);
        service.MoveProject("old", "new", "New");
        room.SetResult(null);
        await tick.WaitAsync(TestTimeouts.Hang);
        Assert.Empty(_started);
        Assert.Equal(("new", BacklogStates.Queued), (service.Store.Get(item.Id)!.Project, service.Store.Get(item.Id)!.State));
    }

    [Fact]
    public async Task The_queue_and_the_pause_switches_survive_a_restart_and_what_a_restart_cut_off_is_settled()
    {
        var first = NewService(Db, maxRunning: 1, instance: "daemon-1");
        var running = Add(first, "a");
        await first.TickAsync(CancellationToken.None);
        var queued = Add(first, "b", prompt: "second task");
        var starting = Add(first, "c");
        first.Store.Put(first.Store.Get(starting.Id)! with { State = BacklogStates.Starting, Attempts = 2 });
        first.SetPaused("b", true);
        first.SetPaused(null, true);
        first.Dispose();
        _live.Clear(); // the daemon and its terminals are gone

        var second = NewService(Db, maxRunning: 1, instance: "daemon-2");
        Assert.True(second.Store.IsPersistent);
        Assert.Equal(3, second.List().Count);
        Assert.True(second.Pause.Global);
        Assert.Contains("b", second.Pause.Projects);
        Assert.Equal("second task", second.Store.Get(queued.Id)!.Prompt);
        // Caught mid-start: queued again, saying why.
        var requeued = second.Store.Get(starting.Id)!;
        Assert.Equal(BacklogStates.Queued, requeued.State);
        Assert.StartsWith("interrupted", requeued.Reason);
        Assert.Equal(1, requeued.Attempts); // its agent never began: no try

        // A running item of the daemon that went is given the adoption grace (a live upgrade hands terminals over)…
        await second.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, second.Store.Get(running.Id)!.State);
        // …then, with no live terminal behind it, it is finished as interrupted, never re-run.
        _time.Advance(BacklogService.AdoptionGrace + TimeSpan.FromSeconds(1));
        await second.TickAsync(CancellationToken.None);
        var settled = second.Store.Get(running.Id)!;
        Assert.Equal(BacklogStates.Finished, settled.State);
        Assert.StartsWith("interrupted", settled.Reason);
        Assert.Empty(_started.Where(id => id != running.Id));
    }

    [Fact]
    public async Task A_running_item_whose_terminal_was_handed_over_stays_running()
    {
        var first = NewService(Db, instance: "daemon-1");
        var item = Add(first, "a");
        await first.TickAsync(CancellationToken.None);
        first.Dispose();

        var second = NewService(Db, instance: "daemon-2");
        _time.Advance(BacklogService.AdoptionGrace + TimeSpan.FromSeconds(1));
        await second.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, second.Store.Get(item.Id)!.State);
    }

    // ---- another session server on the same file (tests/Statewalk/models/backlog-displaced.kdl) ----

    /// <summary>Two servers on one file, the first of which has lost its path. Each knows only its own terminals.</summary>
    private (BacklogService Displaced, BacklogService Serving, BacklogItem Running) TwoServers(int maxRunning = 2)
    {
        var displaced = NewService(Db, maxRunning, "daemon-1", pid: 1);
        var running = Add(displaced, "a");
        displaced.TickAsync(CancellationToken.None).GetAwaiter().GetResult();
        var serving = NewService(Db, maxRunning, "daemon-2", pid: 2);
        serving.IsLive = pid => pid != "p-" + running.Id && _live.Contains(pid);
        displaced.GiveUp();
        return (displaced, serving, displaced.Store.Get(running.Id)!);
    }

    private BacklogLease Lease() => new("h", "grant", null, 60, _time.GetUtcNow().UtcDateTime, null, BacklogLease.Held);

    private BacklogItem? InFile(string id) => new BacklogStore(Db).Get(id);

    [Fact]
    public async Task A_displaced_server_starts_nothing_and_takes_no_change()
    {
        var first = NewService(Db, pid: 1);
        var item = Add(first, "a");
        var serving = NewService(Db, instance: "daemon-2", pid: 2);
        first.GiveUp();

        await first.TickAsync(CancellationToken.None);
        Assert.Empty(_started);
        Assert.Null(first.Add(new BacklogService.AddRequest("b", "B", BacklogAgents.Claude, "more", null, null, BacklogPriority.Normal, null, null, null)).Item);
        Assert.Equal(BacklogStates.Queued, InFile(item.Id)!.State);

        await serving.TickAsync(CancellationToken.None);
        Assert.Equal([item.Id], _started);
        await first.TickAsync(CancellationToken.None);
        Assert.Equal([item.Id], _started);
    }

    [Fact]
    public void A_run_taken_over_from_another_server_keeps_when_it_was_reopened()
    {
        var first = NewService(Db, pid: 1);
        var item = Add(first, "a");
        var serving = NewService(Db, instance: "daemon-2", pid: 2);
        var at = _time.GetUtcNow().UtcDateTime;
        first.Store.Put(item with { State = BacklogStates.Running, DaemonInstanceId = first.Store.InstanceId, ProcessId = "p-1", StartedAt = at.AddHours(-1), Reopened = true, ReopenedAt = at });

        Assert.Single(serving.Store.TakeRuns([item.Id])!);
        Assert.Equal((true, at), (serving.Store.Get(item.Id)!.Reopened, serving.Store.Get(item.Id)!.ReopenedAt));
    }

    [Fact]
    public async Task A_server_that_does_not_know_yet_that_it_is_displaced_does_not_start_what_the_other_one_runs()
    {
        var first = NewService(Db, pid: 1);
        var item = Add(first, "a");
        var next = Add(first, "b");
        // Older than the time in which it asks the file for all of them: the start itself is refused.
        _time.Advance(BacklogService.AdoptionGrace * 2);
        var serving = NewService(Db, maxRunning: 1, instance: "daemon-2", pid: 2);
        serving.IsLive = pid => pid == "p-" + item.Id;
        first.IsLive = pid => pid == "p-" + next.Id;
        await serving.TickAsync(CancellationToken.None);
        Assert.Equal([item.Id], _started);

        await first.TickAsync(CancellationToken.None);
        Assert.Equal([item.Id, next.Id], _started); // each once: the first server goes on to the next item
        Assert.Equal("daemon-2", InFile(item.Id)!.DaemonInstanceId);

        // The serving one learns of what was started after it read the file, and counts it.
        await serving.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, serving.Store.Get(next.Id)!.State);
        Assert.Equal("daemon-1", serving.Store.Get(next.Id)!.DaemonInstanceId);
    }

    [Fact]
    public async Task A_displaced_server_records_the_end_of_its_own_item_and_the_other_one_finishes_it()
    {
        var (displaced, serving, running) = TwoServers();
        var told = new List<string>();
        serving.LeaseEnded = (i, succeeded, _) => told.Add($"{i.Id} {succeeded}");
        serving.Store.Put(serving.Store.Get(running.Id)! with
        {
            Title = "renamed", Lease = Lease(),
        });

        Assert.Equal(BacklogService.Outcome.Done, serving.SetLanding(running.Id, BacklogLanding.Landed, running.ProcessId));
        _live.Clear();
        displaced.OnExited(running.ProcessId!, 0);
        var ended = InFile(running.Id)!;
        Assert.Equal(BacklogStates.Finished, ended.State);
        Assert.Equal(0, ended.ExitCode);
        Assert.NotNull(ended.EndedAt);
        Assert.Equal("renamed", ended.Title); // what the serving one wrote is not replaced

        await serving.TickAsync(CancellationToken.None);
        var seen = serving.Store.Get(running.Id)!;
        Assert.Equal((BacklogStates.Finished, (int?)0), (seen.State, seen.ExitCode));
        Assert.Equal([running.Id + " True"], told);
    }

    [Fact]
    public void A_displaced_server_leaves_a_row_alone_that_was_changed_meanwhile()
    {
        var (displaced, serving, running) = TwoServers();
        // Started again by the serving one: another run of the same item.
        serving.Store.Put(serving.Store.Get(running.Id)! with { ProcessId = "p-new", DaemonInstanceId = "daemon-2", StartedAt = running.StartedAt!.Value.AddMinutes(5) });

        displaced.OnExited(running.ProcessId!, 1);
        var row = InFile(running.Id)!;
        Assert.Equal((BacklogStates.Running, "p-new", (int?)null), (row.State, row.ProcessId, row.ExitCode));
    }

    [Fact]
    public async Task The_items_of_a_living_server_are_left_running_until_it_has_gone()
    {
        var (_, serving, running) = TwoServers();
        _time.Advance(BacklogService.AdoptionGrace * 4);
        await serving.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, InFile(running.Id)!.State);

        _gone.Add(1);
        await serving.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, InFile(running.Id)!.State); // its terminal may still be taken over
        _time.Advance(BacklogService.AdoptionGrace + TimeSpan.FromSeconds(1));
        await serving.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Finished, InFile(running.Id)!.State);
        Assert.StartsWith("interrupted", InFile(running.Id)!.Reason);
    }

    [Fact]
    public async Task A_start_of_a_living_server_is_queued_again_only_once_that_server_has_gone()
    {
        var first = NewService(Db, pid: 1);
        var item = Add(first, "a");
        first.Store.Put(first.Store.Get(item.Id)! with { State = BacklogStates.Starting, Attempts = 1, DaemonInstanceId = "daemon-1", Owner = new(1, 1) });

        var serving = NewService(Db, instance: "daemon-2", pid: 2);
        await serving.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Starting, InFile(item.Id)!.State);
        Assert.Empty(_started);

        _gone.Add(1);
        await serving.TickAsync(CancellationToken.None);
        Assert.Equal([item.Id], _started);
        Assert.Equal("daemon-2", InFile(item.Id)!.DaemonInstanceId);
    }

    /// <summary>The first server's start is under way, the serving one has read it, and then the start comes to nothing.</summary>
    [Theory]
    [InlineData("later")]
    [InlineData("failed")]
    [InlineData("skipped")]
    public async Task What_became_of_a_start_is_seen_by_the_server_that_read_it_as_starting(string outcome)
    {
        var first = NewService(Db, pid: 1);
        var item = Add(first, "a");
        BacklogService? serving = null;
        var removed = new List<string>();
        first.Claim = (_, _) =>
        {
            serving = NewService(Db, instance: "daemon-2", pid: 2);
            serving.Removed += removed.Add;
            return Task.FromResult(outcome switch
            {
                "later" => BacklogClaim.None with { Wait = "no answer" },
                "skipped" => BacklogClaim.None with { Skip = "taken" },
                _ => BacklogClaim.None,
            });
        };
        if (outcome == "failed") first.Start = (_, _, _, _) => Task.FromResult(BacklogStartResult.Failed("no", final: true));
        await first.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Starting, serving!.Store.Get(item.Id)!.State);

        first.GiveUp();
        await serving.TickAsync(CancellationToken.None);
        Assert.Equal(outcome switch { "later" => BacklogStates.Queued, "failed" => BacklogStates.Failed, _ => null }, serving.Store.Get(item.Id)?.State);
        Assert.Equal(outcome == "skipped" ? [item.Id] : [], removed);
    }

    [Fact]
    public async Task What_the_other_server_runs_is_not_removed_by_one_that_has_it_waiting()
    {
        var first = NewService(Db, pid: 1);
        var item = Add(first, "a");
        var serving = NewService(Db, instance: "daemon-2", pid: 2);
        await first.TickAsync(CancellationToken.None);

        Assert.NotEqual(BacklogService.Outcome.Done, serving.Remove(item.Id));
        Assert.Equal(BacklogStates.Running, InFile(item.Id)!.State);
        Assert.Equal(BacklogStates.Running, serving.Store.Get(item.Id)!.State);
    }

    [Fact]
    public async Task The_items_of_a_displaced_server_count_toward_the_limit()
    {
        var (displaced, serving, running) = TwoServers(maxRunning: 1);
        var waiting = Add(serving, "b");
        await serving.TickAsync(CancellationToken.None);
        Assert.Equal([running.Id], _started);

        displaced.OnExited(running.ProcessId!, 0);
        await serving.TickAsync(CancellationToken.None);
        Assert.Equal([running.Id, waiting.Id], _started);
    }

    [Fact]
    public async Task A_start_under_way_when_the_path_is_lost_is_put_back_with_its_lease()
    {
        var first = NewService(Db, pid: 1);
        var item = Add(first, "a");
        var lease = Lease();
        first.Claim = (_, _) =>
        {
            first.GiveUp();
            return Task.FromResult(new BacklogClaim(lease));
        };
        await first.TickAsync(CancellationToken.None);

        Assert.Empty(_started);
        var row = InFile(item.Id)!;
        Assert.Equal((BacklogStates.Queued, 0), (row.State, row.Attempts));
        Assert.Equal("grant", row.Lease?.Grant);
    }

    [Fact]
    public async Task A_displaced_server_stays_out_of_the_backlog_after_a_hand_over_that_failed()
    {
        var first = NewService(Db, pid: 1);
        var item = Add(first, "a");
        await first.FreezeAsync(TestTimeouts.Hang);
        first.GiveUp();
        first.ResumeAfterHandover(() => { });
        await first.TickAsync(CancellationToken.None);
        Assert.Empty(_started);
        Assert.Equal(BacklogStates.Queued, InFile(item.Id)!.State);
    }

    [Fact]
    public void A_newer_schema_is_left_alone_and_nothing_is_accepted()
    {
        Directory.CreateDirectory(_root);
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"PRAGMA user_version = {BacklogStore.SchemaVersion + 1}";
            cmd.ExecuteNonQuery();
        }
        var store = new BacklogStore(Db);
        Assert.False(store.IsPersistent);
        Assert.Empty(store.List());

        // Nothing to lose, so a live upgrade may go on.
        Assert.True(store.SaveAll() && store.Flush());
        Assert.False(store.Commit(pause: new BacklogPause(true, new HashSet<string> { "a" })));
        Assert.Equal((false, 0), (store.Pause.Global, store.Pause.Projects.Count));
        Assert.Equal("Can't save the backlog: its file was written by a newer version of BeagleTerm", store.SaveError);
    }

    [Fact]
    public void A_title_defaults_to_the_first_line_of_the_prompt_and_the_terminal_leads_with_the_project()
    {
        var s = NewService();
        var item = Add(s, "bt", prompt: "\n  Fix the login bug in the auth module, which has been failing since the last upgrade of the provider\nmore");
        Assert.True(item.Title.Length <= BacklogNames.DefaultTitleChars);
        Assert.StartsWith("Fix the login bug", item.Title);
        Assert.EndsWith("…", item.Title);
        Assert.Equal("BT: " + item.Title, BacklogNames.TerminalName(item));
    }

    [Fact]
    public void Each_agent_starts_interactive_with_its_first_prompt()
    {
        var (claude, claudeArgs) = BacklogAgents.Argv(BacklogAgents.Claude, "fix the bug");
        Assert.Equal("claude", claude);
        Assert.Equal(["fix the bug"], claudeArgs);
        // agy's -p is print mode (non-interactive); -i / --prompt-interactive keeps the session open.
        var (agy, agyArgs) = BacklogAgents.Argv(BacklogAgents.Agy, "fix the bug");
        Assert.Equal("agy", agy);
        Assert.Equal(["-i", "fix the bug"], agyArgs);
        Assert.Equal(["-i", "-p looks like a flag"], BacklogAgents.Argv(BacklogAgents.Agy, "-p looks like a flag").Args);
    }

    [Theory]
    [InlineData("/claude chat: questions with options\n\nThe text")]
    [InlineData("\n /claude chat")]
    [InlineData("!important: fix it")]
    public void A_task_that_begins_like_a_command_reaches_its_agent_as_words(string prompt)
    {
        Assert.Equal(["Task: " + prompt.TrimStart()], BacklogAgents.Argv(BacklogAgents.Claude, prompt).Args);
        Assert.Equal(["-i", "Task: " + prompt.TrimStart()], BacklogAgents.Argv(BacklogAgents.Agy, prompt).Args);
    }

    [Fact]
    public void Only_a_first_character_the_agent_takes_for_its_own_is_kept_from_it()
    {
        Assert.Equal(["Task: --resume loses the folder"], BacklogAgents.Argv(BacklogAgents.Claude, "--resume loses the folder").Args);
        foreach (var plain in new[] { "# Heading", "@name said so", "fix /claude, not !this" })
            Assert.Equal([plain], BacklogAgents.Argv(BacklogAgents.Claude, plain).Args);
    }

    [Fact]
    public async Task One_item_runs_in_the_checkout_a_concurrent_one_gets_a_worktree_and_the_checkout_is_used_again_once_free()
    {
        var worktrees = new FakeWorktrees(_root);
        var s = NewService(maxRunning: 3);
        s.Worktrees = worktrees;
        var first = Add(s, "a");

        await s.TickAsync(CancellationToken.None);
        Assert.Equal(Checkout("a"), _ranIn[first.Id]);
        Assert.Null(s.Store.Get(first.Id)!.Worktree);
        Assert.Empty(worktrees.Created);

        // Started while the first still works in the checkout: its own worktree, recorded on the item.
        var second = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        var concurrent = s.Store.Get(second.Id)!;
        Assert.Equal(BacklogStates.Running, concurrent.State);
        Assert.NotNull(concurrent.Worktree);
        Assert.Equal("bl/" + second.Id, concurrent.Worktree!.Branch);
        Assert.Equal("active", concurrent.WorktreeState);
        Assert.Equal(concurrent.Worktree.Path, _ranIn[second.Id]);
        Assert.Equal(concurrent.Worktree.Path, concurrent.RanIn);

        // Another project's item is not affected by project a's checkout.
        var other = Add(s, "b");
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(Checkout("b"), _ranIn[other.Id]);

        // The first ends: the checkout is free, so the next item of the project runs there again.
        s.OnExited("p-" + first.Id, 0);
        var third = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(Checkout("a"), _ranIn[third.Id]);
        Assert.Null(s.Store.Get(third.Id)!.Worktree);
        Assert.Equal([second.Id], worktrees.Created);
    }

    private BacklogItem AddAgy(BacklogService s, bool asks = false) =>
        s.Add(new BacklogService.AddRequest("a", "A", BacklogAgents.Agy, "do it", null, null, BacklogPriority.Normal, null, null, null,
            Model: "gemini-helium-high", AsksPermissions: asks)).Item!;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Agy_asks_nothing_and_gets_its_own_worktree_unless_it_is_to_ask(bool asks)
    {
        var s = NewService();
        s.Worktrees = new FakeWorktrees(_root);
        var item = AddAgy(s, asks);

        await s.TickAsync(CancellationToken.None);

        var now = s.Store.Get(item.Id)!;
        Assert.Equal(asks ? Checkout("a") : now.Worktree!.Path, _ranIn[item.Id]);
        Assert.Equal(asks ? null : true, now.PermissionsSkipped);
    }

    [Fact]
    public async Task An_item_that_is_to_ask_asks_whoever_writes_its_task_anew()
    {
        var s = NewService();
        s.Worktrees = new FakeWorktrees(_root);
        var item = AddAgy(s, asks: true);
        s.Update(item.Id, null, null, "do that", byUser: false, starts: _ => new(BacklogAgents.Claude, null, null));
        s.Update(item.Id, null, null, "do this", byUser: false, starts: _ => new(BacklogAgents.Agy, null, null));

        await s.TickAsync(CancellationToken.None);

        var now = s.Store.Get(item.Id)!;
        Assert.Equal((BacklogStates.Running, null, true), (now.State, now.PermissionsSkipped, now.AsksPermissions));
    }

    [Theory]
    [InlineData(true, "removed", 0)]
    [InlineData(true, "kept: its state could not be read", 1)]
    [InlineData(false, "removed", 0)]
    public async Task Without_a_worktree_it_starts_in_the_checkout_and_is_asked(bool fails, string cleanup, int kept)
    {
        var s = NewService();
        s.Worktrees = new FakeWorktrees(_root) { Fails = fails, OutsideGit = !fails, CleanupState = cleanup };
        var item = AddAgy(s);

        await s.TickAsync(CancellationToken.None);

        var now = s.Store.Get(item.Id)!;
        Assert.Equal((BacklogStates.Running, false), (now.State, now.PermissionsSkipped));
        Assert.Equal(Checkout("a"), _ranIn[item.Id]);
        Assert.Equal((null, null), (now.Worktree, now.WorktreeState));
        Assert.Equal(kept, now.KeptWorktrees?.Count ?? 0);
    }

    [Fact]
    public async Task Without_a_worktree_it_does_not_start_beside_another_agent()
    {
        var s = NewService();
        s.Worktrees = new FakeWorktrees(_root) { Fails = true };
        s.AgentFolders = () => [Checkout("a")];
        var item = AddAgy(s);

        await s.TickAsync(CancellationToken.None);

        Assert.Empty(_started);
        Assert.Null(s.Store.Get(item.Id)!.PermissionsSkipped);
    }

    [Fact]
    public void An_item_stored_before_models_starts_as_it_did()
    {
        var old = System.Text.Json.JsonSerializer.Serialize(new { Id = "bl_1", Project = "a", ProjectName = "A", Agent = "agy", Prompt = "do it", Title = "t" });
        var item = System.Text.Json.JsonSerializer.Deserialize<BacklogItem>(old)!;
        Assert.Equal((null, null, false, null), (item.Model, item.Effort, item.AsksPermissions, item.PermissionsSkipped));
        var source = System.Text.Json.JsonSerializer.Deserialize<BacklogSourceConfig>("""{"Id":"src_1","Kind":"fake","Project":"a","ProjectName":"A","Agent":"agy","SkipPermissions":false}""")!;
        Assert.Equal(("agy", null, null), source.StartFor(["helium"]));
        Assert.False(source.AsksPermissions); // stored when agy asked unless the user said otherwise
    }

    [Fact]
    public void The_model_and_effort_go_on_the_command_line_and_the_rest_only_in_its_own_worktree()
    {
        Assert.Equal(["--model", "opus", "--effort", "xhigh", "fix it"], BacklogAgents.Argv("claude", "fix it", "opus", "xhigh", "/w/own", true).Args);
        Assert.Equal(["--effort", "low", "-i", "fix it"], BacklogAgents.Argv("agy", "fix it", effort: "low", autoRules: true).Args);
        var own = BacklogAgents.Argv("agy", "fix it", "gemini-helium-high", null, "/w/own", true).Args;
        Assert.Equal(["--model", "gemini-helium-high", "--settings", AgyAutoRules.Settings("/w/own", true, null, OperatingSystem.IsWindows()), "-i", "fix it"], own);
        Assert.Equal(["--settings", "{\"trustedWorkspaces\":[\"/w/own\"]}", "-i", "fix it"], BacklogAgents.Argv("agy", "fix it", ownFolder: "/w/own").Args);
    }

    [Theory]
    [InlineData("claude", "opus", "max", true)]
    [InlineData("claude", "gemini-helium-high", null, false)]
    [InlineData("claude", null, "huge", false)]
    [InlineData("agy", "gemini-4-neon-high", null, true)]
    [InlineData("agy", "gemini-4-neon-high", "high", false)]
    [InlineData("agy", null, "medium", true)]
    [InlineData("agy", "gemini-4-argon-high", null, false)]
    [InlineData("agy", "--dangerously-skip-permissions", null, false)]
    [InlineData("codex", null, null, false)]
    public void Only_a_known_model_and_effort_can_be_asked_for(string agent, string? model, string? effort, bool takes) =>
        Assert.Equal(takes, BacklogAgents.Problem(agent, model, effort) is null);

    [Fact]
    public async Task An_agent_nobody_queued_holds_the_folder_it_works_in_as_an_item_does()
    {
        var worktrees = new FakeWorktrees(_root);
        var s = NewService(maxRunning: 3);
        s.Worktrees = worktrees;
        // A chat in a folder inside the project's working tree, and one elsewhere.
        Directory.CreateDirectory(Path.Combine(Checkout("a"), ".git"));
        var inside = Directory.CreateDirectory(Path.Combine(Checkout("a"), "src")).FullName;
        s.AgentFolders = () => [inside];

        var a = Add(s, "a");
        var b = Add(s, "b");
        await s.TickAsync(CancellationToken.None);
        await s.TickAsync(CancellationToken.None);

        Assert.Equal(s.Store.Get(a.Id)!.Worktree!.Path, _ranIn[a.Id]);
        Assert.Equal(Checkout("b"), _ranIn[b.Id]);
        Assert.Equal([a.Id], worktrees.Created);
    }

    [Fact]
    public async Task An_agent_that_comes_while_the_item_is_being_started_still_counts()
    {
        var s = NewService();
        s.Worktrees = new FakeWorktrees(_root);
        string[] agents = [];
        s.AgentFolders = () => agents;
        s.Claim = (_, _) =>
        {
            agents = [Checkout("a")]; // the user opens one while the item's source is asked
            return Task.FromResult(BacklogClaim.None);
        };
        var a = Add(s, "a");

        await s.TickAsync(CancellationToken.None);

        Assert.Equal(s.Store.Get(a.Id)!.Worktree!.Path, _ranIn[a.Id]);
    }

    [SkippableFact]
    public async Task An_agent_that_names_the_folder_through_a_link_works_in_it_all_the_same()
    {
        Skip.If(OperatingSystem.IsWindows(), "a link needs a right there");
        var s = NewService();
        s.Worktrees = new FakeWorktrees(_root);
        var link = Path.Combine(_root, "link");
        Directory.CreateSymbolicLink(link, Checkout("a"));
        s.AgentFolders = () => [link];
        var a = Add(s, "a");

        await s.TickAsync(CancellationToken.None);

        Assert.Equal(s.Store.Get(a.Id)!.Worktree!.Path, _ranIn[a.Id]);
    }

    [Fact]
    public async Task Outside_git_an_item_waits_for_the_agent_in_its_folder_and_holds_nobody_else_up()
    {
        var s = NewService();
        s.Worktrees = new FakeWorktrees(_root) { OutsideGit = true };
        string Folder(string project) => Directory.CreateDirectory(Path.Combine(_root, "plain", project)).FullName;
        s.ProjectRoot = Folder;
        var folder = Folder("a");
        string[] agents = [folder];
        s.AgentFolders = () => agents;
        var asked = new List<string>();
        s.Claim = (item, _) => { asked.Add(item.Id); return Task.FromResult(BacklogClaim.None); };
        var a = Add(s, "a");
        var b = Add(s, "b");

        await s.TickAsync(CancellationToken.None);
        await s.TickAsync(CancellationToken.None);

        var waits = s.Store.Get(a.Id)!;
        Assert.Equal((BacklogStates.Queued, 0, BacklogService.FolderTakenText), (waits.State, waits.Attempts, waits.Reason));
        Assert.Equal([b.Id], _started);
        Assert.Equal([b.Id], asked); // nothing is claimed in its source for an item that only waits

        // The agent goes: the item runs in the folder itself.
        agents = [];
        _time.Advance(BacklogService.FolderRetry);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(folder, _ranIn[a.Id]);
        Assert.Null(s.Store.Get(a.Id)!.Reason);
    }

    /// <summary>
    /// Finished agents give their slots up and stay in their folders, and a project's folder is the one an agent was last
    /// active in: the next item must not land in the worktree of an agent that is still there.
    /// </summary>
    [Fact]
    public async Task An_item_never_starts_in_the_worktree_of_another_items_agent()
    {
        var s = NewService(maxRunning: 1);
        s.Worktrees = new FakeWorktrees(_root);
        var newest = Checkout("a");
        s.ProjectRoot = _ => newest;
        var done = Done(idleMinutes: 60);
        s.FactsOf = _ => done;
        var folders = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var item = Add(s, "a");
            await s.TickAsync(CancellationToken.None);
            newest = _ranIn[item.Id];
            folders.Add(newest);
            await s.TickAsync(CancellationToken.None);
            _time.Advance(BacklogService.IdleGrace);
        }
        Assert.Equal(3, folders.Distinct().Count());
        Assert.All(s.Store.List().Where(i => i.Worktree is not null), i => Assert.Equal(Checkout("a"), i.Worktree!.Checkout));

        // Named outright, a folder where an agent still works is taken as well.
        // So is a folder inside it, and whichever project it was added for.
        var inside = Directory.CreateDirectory(Path.Combine(folders[1], "src")).FullName;
        foreach (var (project, cwd) in new[] { ("a", folders[1]), ("a", inside), ("b", inside), ("a", Path.Combine(folders[1], ".")) })
        {
            var named = s.Add(new BacklogService.AddRequest(project, project, BacklogAgents.Claude, "do it", null, cwd, BacklogPriority.Normal, null, null, null)).Item!;
            await s.TickAsync(CancellationToken.None);
            Assert.DoesNotContain(_ranIn[named.Id], folders.Append(inside));
            await s.TickAsync(CancellationToken.None);
            _time.Advance(BacklogService.IdleGrace);
        }
    }

    [Fact]
    public async Task A_finished_items_worktree_is_cleaned_up_and_the_item_says_what_became_of_it()
    {
        var worktrees = new FakeWorktrees(_root) { CleanupState = "kept: uncommitted changes" };
        var s = NewService(maxRunning: 3);
        s.Worktrees = worktrees;
        var first = Add(s, "a");
        var second = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        var wt = s.Store.Get(second.Id)!.Worktree!;

        // The checkout's item ending touches no worktree.
        s.OnExited("p-" + first.Id, 0);
        await s.CleanupsSettled();
        Assert.Empty(worktrees.CleanedUp);

        s.OnExited("p-" + second.Id, 0);
        await s.CleanupsSettled();
        Assert.Equal([wt.Path], worktrees.CleanedUp);
        Assert.Equal("kept: uncommitted changes", s.Store.Get(second.Id)!.WorktreeState);
    }

    /// <summary>Git was busy, or slow for a moment: that says nothing of the worktree, and it stayed for ever.</summary>
    [Fact]
    public async Task A_worktree_git_gave_no_answer_about_is_looked_at_again_a_few_times()
    {
        var worktrees = new FakeWorktrees(_root) { CleanupState = GitBacklogWorktrees.BranchUnread };
        var s = NewService(maxRunning: 3);
        s.Worktrees = worktrees;
        Add(s, "a");
        var item = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        async Task Tick() { await s.TickAsync(CancellationToken.None); await s.CleanupsSettled(); }
        async Task Later() { _time.Advance(TimeSpan.FromMinutes(6)); await Tick(); }

        s.OnExited("p-" + item.Id, 0);
        await s.CleanupsSettled();
        Assert.Equal(GitBacklogWorktrees.BranchUnread, s.Store.Get(item.Id)!.WorktreeState);
        // Not all at once: what keeps git busy lasts longer than a few ticks.
        for (var i = 0; i < 10; i++) await Tick();
        Assert.Single(worktrees.CleanedUp);
        for (var i = 0; i < 10; i++) await Later();
        Assert.Equal(5, worktrees.CleanedUp.Count);

        var again = Add(s, "a");
        await Tick();
        s.OnExited("p-" + again.Id, 0);
        await s.CleanupsSettled();
        worktrees.CleanupState = "removed";
        await Later();
        Assert.Equal("removed", s.Store.Get(again.Id)!.WorktreeState);
    }

    [Fact]
    public async Task A_worktree_made_for_a_start_that_failed_is_cleaned_up()
    {
        var worktrees = new FakeWorktrees(_root);
        var s = NewService(maxRunning: 3);
        s.Worktrees = worktrees;
        var first = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        _startResult = _ => BacklogStartResult.Failed("spawn-failed: IOException");
        var second = Add(s, "a");

        await s.TickAsync(CancellationToken.None);
        await s.CleanupsSettled();
        Assert.Equal(BacklogStates.Queued, s.Store.Get(second.Id)!.State);
        Assert.Single(worktrees.CleanedUp);
        Assert.Equal("removed", s.Store.Get(second.Id)!.WorktreeState);
        Assert.Equal(BacklogStates.Running, s.Store.Get(first.Id)!.State);
    }

    [Fact]
    public async Task Clear_finished_forgets_ended_items_of_one_project_or_all_and_nothing_else()
    {
        var s = NewService(maxRunning: 3);
        var removed = new List<string>();
        s.Removed = removed.Add;
        var doneA = Add(s, "a");
        var doneB = Add(s, "b");
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(doneA.Id, BacklogLanding.Landed, "p-" + doneA.Id));
        s.OnExited("p-" + doneA.Id, 0);
        s.OnExited("p-" + doneB.Id, 1);
        var runningA = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        var queuedA = Add(s, "a");
        s.SetPaused(null, true);

        Assert.Equal(1, s.ClearEnded("a").Removed);
        Assert.Equal([doneA.Id], removed);
        Assert.NotNull(s.Store.Get(doneB.Id));

        Assert.Equal(1, s.ClearEnded(null).Removed);
        Assert.Null(s.Store.Get(doneB.Id));
        Assert.Equal(BacklogStates.Running, s.Store.Get(runningA.Id)!.State);
        Assert.Equal(BacklogStates.Queued, s.Store.Get(queuedA.Id)!.State);
        Assert.Equal((BacklogService.Outcome.Done, 0), s.ClearEnded(null));
    }

    /// <summary>
    /// What a running item's terminal asks is not a change of the item, so the tick announces it: once when the
    /// question appears, once when it is another one, once when it is answered, and never for the same one again.
    /// </summary>
    [Fact]
    public async Task What_a_running_item_asks_is_announced_when_it_changes_and_only_then()
    {
        using var s = NewService();
        string? activity = "working";
        ActivityWhy.Why? why = null;
        s.ActivityOf = _ => activity;
        s.WhyOf = _ => why;
        Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        await s.TickAsync(CancellationToken.None);
        var said = new List<string?>();
        s.Changed = i => said.Add(s.WhyOf(i.ProcessId!)?.Detail);

        await s.TickAsync(CancellationToken.None);
        Assert.Empty(said);

        activity = "needs-input";
        why = new ActivityWhy.Why(ActivityWhy.NeedsYou, "Waiting on you", "Trust this folder?", null, _time.GetUtcNow().UtcDateTime, null);
        await s.TickAsync(CancellationToken.None);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(["Trust this folder?"], said);

        why = why with { Detail = "Run a command?" };
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(["Trust this folder?", "Run a command?"], said);

        // A later age alone is not news: windows count it themselves.
        why = why with { AgeFrom = why.AgeFrom!.Value.AddMinutes(1) };
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(2, said.Count);

        activity = "working";
        why = null;
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(["Trust this folder?", "Run a command?", null], said);
    }

    // ---- chat threads share the count (docs/design/chat-threads.md §3.8) --------------------------------------

    [Fact]
    public async Task AThreadAndTheItemsShareOneCount()
    {
        var s = NewService();
        Assert.Null(s.TryTake("t1"));
        Add(s, "a");
        Add(s, "b");
        await s.TickAsync(CancellationToken.None);

        Assert.Single(_started);
        Assert.Equal(2, s.RunningCount);
        Assert.Equal("2 of 2 agents running (1 in chat threads)", s.CapacityNow().Text);

        s.Free("t1");
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(2, _started.Count);
    }

    [Fact]
    public async Task AThreadThatGoesOnWhileAnItemStarts_IsCountedBeforeItsTerminalOpens()
    {
        var s = NewService(maxRunning: 1);
        var wentOn = false;
        s.RecountThreads = () => { if (wentOn) s.Hold("t1"); };
        s.Capacity = new FakeCapacity { Acquiring = () => wentOn = true };
        Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        Assert.Empty(_started);
        Assert.Equal((1, 1), (s.ThreadCount, s.RunningCount));
    }

    [Fact]
    public async Task AWaitingThread_GoesBeforeTheNextItem_UntilItStopsAsking()
    {
        var s = NewService(maxRunning: 1);
        Assert.Null(s.TryTake("t1"));
        Assert.NotNull(s.TryTake("t2"));
        Assert.NotNull(s.TryTake("t3"));
        Add(s, "a");

        s.Free("t1");
        await s.TickAsync(CancellationToken.None);
        Assert.Empty(_started);
        Assert.NotNull(s.TryTake("t3")); // t2 asked first
        Assert.Null(s.TryTake("t2"));

        s.Free("t2");
        _time.Advance(BacklogService.ThreadWaitExpiry + TimeSpan.FromSeconds(1));
        await s.TickAsync(CancellationToken.None);
        Assert.Single(_started);
    }

    [Fact]
    public void AThreadAsksTheCapacityProviderToo_AndLosesNoSlotToIt()
    {
        var s = NewService();
        var capacity = new FakeCapacity { State = BacklogRoom.Full };
        s.Capacity = capacity;
        Assert.Equal("2 of 2 slots busy", s.TryTake("t1"));
        Assert.Equal(0, s.RunningCount);
        capacity.State = BacklogRoom.Free;
        Assert.Null(s.TryTake("t1"));
        Assert.Null(s.TryTake("t1")); // asking again takes no second one
        Assert.Equal(1, s.RunningCount);
    }

    [Fact]
    public void ARunningThreadWhoseProcessIsGone_IsNotCounted_AStartingOneIs()
    {
        var s = NewService();
        s.TryTake("starting");
        s.TryTake("m1");
        s.HandOver("m1", "p1");
        Assert.Equal(2, s.ThreadCount);
        s.KeepLive(_ => false);
        Assert.Equal(1, s.ThreadCount);
    }

    [Fact]
    public async Task AnEndToldAgainAfterAStart_DoesNotTakeTheSlotOfAThreadThatIsBackMeanwhile()
    {
        var s = NewService();
        Assert.Null(s.TryTake("chat"));
        s.HandOver("chat", "chat");
        Add(s, "a");
        _startResult = i =>
        {
            s.OnExited("chat", 0); // no item's: kept until the start is through
            Assert.Null(s.TryTake("chat"));
            s.HandOver("chat", "chat");
            return BacklogStartResult.Started(i.ProcessId!);
        };
        await s.TickAsync(CancellationToken.None);
        Assert.Single(_started);
        Assert.Equal((1, 2), (s.ThreadCount, s.RunningCount));
    }

    // ---- a live upgrade: one daemon at a time acts on the queue (tests/Statewalk/models/backlog-handover.kdl) ----

    [Fact]
    public async Task A_freeze_waits_for_the_start_under_way_and_nothing_starts_until_the_hand_over_failed()
    {
        var s = NewService(Db);
        var spawn = new TaskCompletionSource<BacklogStartResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new List<string>();
        s.Start = (item, _, _, _) => { asked.Add(item.Id); return spawn.Task; };
        var first = Add(s, "a");
        var second = Add(s, "b");
        var tick = s.TickAsync(CancellationToken.None);

        var freeze = s.FreezeAsync(TestTimeouts.Hang);
        Assert.False(freeze.IsCompleted);
        _live.Add("p-1");
        spawn.SetResult(BacklogStartResult.Started("p-1"));
        Assert.True(await freeze.WaitAsync(TestTimeouts.Hang));
        await tick.WaitAsync(TestTimeouts.Hang);
        // What the next daemon reads is settled: started with its terminal, or still queued.
        var onDisk = new BacklogStore(Db);
        Assert.Equal((BacklogStates.Running, "p-1"), (onDisk.Get(first.Id)!.State, onDisk.Get(first.Id)!.ProcessId));
        Assert.Equal(BacklogStates.Queued, onDisk.Get(second.Id)!.State);

        await s.TickAsync(CancellationToken.None);
        Assert.Equal([first.Id], asked);

        s.ResumeAfterHandover();
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([first.Id, second.Id], asked);
    }

    [Fact]
    public async Task A_start_that_does_not_end_in_time_calls_the_freeze_off_and_the_queue_goes_on()
    {
        var s = NewService(Db);
        var spawn = new TaskCompletionSource<BacklogStartResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Start = (_, _, _, _) => spawn.Task;
        var item = Add(s, "a");
        var tick = s.TickAsync(CancellationToken.None);

        Assert.False(await s.FreezeAsync(TimeSpan.FromMilliseconds(20)));
        Assert.False(s.IsFrozen);
        Assert.False(await s.SettledAsync(TimeSpan.Zero));

        _live.Add("p-1");
        spawn.SetResult(BacklogStartResult.Started("p-1"));
        await tick.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(BacklogStates.Running, s.Store.Get(item.Id)!.State);
        Assert.True(await s.SettledAsync(TestTimeouts.Hang));
        Assert.True(await s.FreezeAsync(TestTimeouts.Hang));
    }

    private void Sql(string text)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Db};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = text;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task A_change_the_file_did_not_take_is_written_before_the_hand_over_or_there_is_none()
    {
        var s = NewService(Db);
        var item = Add(s, "a");
        var gone = Add(s, "b");
        s.SetPaused("b", true);
        await s.TickAsync(CancellationToken.None);
        FileTakesNothing();
        s.OnExited("p-" + item.Id, 1); // it has ended, and only this daemon knows
        s.Store.Remove(gone.Id);
        Assert.True(await s.FreezeAsync(TestTimeouts.Hang));
        Assert.False(s.Store.SaveAll());
        s.ResumeAfterHandover();
        Assert.False(s.IsFrozen);

        FileTakesWritesAgain();
        await s.TickAsync(CancellationToken.None); // the tick writes what the file missed, and then it is handed over
        var onDisk = new BacklogStore(Db);
        Assert.Equal((BacklogStates.Finished, 1), (onDisk.Get(item.Id)!.State, onDisk.Get(item.Id)!.ExitCode));
        Assert.Null(onDisk.Get(gone.Id));
        Assert.True(await s.FreezeAsync(TestTimeouts.Hang));
        Assert.True(s.Store.SaveAll());
    }

    [Fact]
    public async Task What_only_the_memory_has_outlives_a_failed_hand_over()
    {
        var s = NewService(Db);
        var item = Add(s, "a");
        var gone = Add(s, "b");
        await s.TickAsync(CancellationToken.None);
        Assert.True(await s.FreezeAsync(TestTimeouts.Hang));
        FileTakesNothing();
        s.OnExited("p-" + item.Id, 0);
        s.Store.Remove(gone.Id);
        FileTakesWritesAgain();

        s.ResumeAfterHandover();
        Assert.Equal(BacklogStates.Finished, s.Store.Get(item.Id)!.State);
        Assert.Null(s.Store.Get(gone.Id));
        Add(s, "c"); // the next write carries what the file missed
        Assert.Equal(BacklogStates.Finished, new BacklogStore(Db).Get(item.Id)!.State);
        Assert.Null(new BacklogStore(Db).Get(gone.Id));
    }

    [Fact]
    public async Task A_successor_drops_what_it_could_not_write_before_it_had_the_terminals()
    {
        var donor = NewService(Db);
        var item = Add(donor, "a");
        var successor = NewService(Db, instance: "daemon-2");
        successor.Hold();
        Assert.Throws<InvalidOperationException>(successor.Hold);
        FileTakesNothing();
        successor.Store.Remove(item.Id);
        FileTakesWritesAgain();

        await donor.TickAsync(CancellationToken.None);
        Assert.True(await donor.FreezeAsync(TestTimeouts.Hang));
        donor.Store.LetGo();
        successor.ResumeAfterHandover();
        Assert.Equal(BacklogStates.Running, successor.Store.Get(item.Id)!.State);
    }

    [Fact]
    public async Task What_ends_here_after_the_successor_may_write_does_not_replace_its_row()
    {
        var donor = NewService(Db);
        var item = Add(donor, "a");
        await donor.TickAsync(CancellationToken.None);
        Assert.True(await donor.FreezeAsync(TestTimeouts.Hang));
        Assert.True(donor.Store.HoldWrites());
        donor.OnExited("p-" + item.Id, 1);
        Assert.Equal(BacklogStates.Running, new BacklogStore(Db).Get(item.Id)!.State);

        donor.ResumeAfterHandover(); // it failed after all: what ended here is not lost
        Assert.Equal((BacklogStates.Finished, 1), (donor.Store.Get(item.Id)!.State, donor.Store.Get(item.Id)!.ExitCode));
        Add(donor, "b");
        Assert.Equal(BacklogStates.Finished, new BacklogStore(Db).Get(item.Id)!.State);
    }

    /// <summary>The daemon that ends the item would never see the word, and close its task.</summary>
    [Theory]
    [InlineData("another serves")]
    [InlineData("handing over")]
    public async Task Not_solved_is_refused_where_it_cannot_be_kept(string where)
    {
        var s = NewService(Db);
        var item = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        if (where == "another serves") s.GiveUp();
        else Assert.True(await s.FreezeAsync(TestTimeouts.Hang) && s.Store.HoldWrites());

        Assert.Equal(BacklogService.Outcome.NotSaved, s.SetLanding(item.Id, BacklogLanding.GivenUp));
        Assert.False(s.Store.Get(item.Id)!.Unsolved);
        if (where == "another serves") return;
        s.ResumeAfterHandover();
        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(item.Id, BacklogLanding.GivenUp));
        Assert.True(new BacklogStore(Db).Get(item.Id)!.Unsolved);
    }

    [Fact]
    public void How_long_a_run_took_survives_a_write_held_back_and_reaches_the_next_daemon()
    {
        var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        static BacklogRun Run(string id, DateTime start, int minutes) => new(id, "a", "claude", start, start.AddMinutes(minutes));
        var donor = new BacklogStore(Db);
        var successor = new BacklogStore(Db);
        donor.AddRun(Run("bl_1", at, 5));
        Assert.True(donor.HoldWrites());
        donor.AddRun(Run("bl_2", at.AddHours(1), 7));
        Assert.Equal(["bl_1"], new BacklogStore(Db).Runs().Select(r => r.ItemId));

        donor.Reload(keepUnsaved: true); // the hand-over failed: what was measured meanwhile is written
        Assert.Equal(["bl_1", "bl_2"], donor.Runs().Select(r => r.ItemId));

        successor.AddRun(Run("bl_2", at.AddHours(1), 9)); // measured already: that measure stands
        successor.Reload(keepUnsaved: false);
        Assert.Equal([300, 420], successor.Runs().Select(r => r.HeldSeconds));
    }

    [Fact]
    public async Task A_change_the_file_did_not_take_keeps_it_with_this_daemon()
    {
        var donor = NewService(Db);
        var item = Add(donor, "a");
        await donor.TickAsync(CancellationToken.None);
        Assert.True(await donor.FreezeAsync(TestTimeouts.Hang));
        Assert.True(donor.Store.SaveAll());
        FileTakesNothing();
        donor.OnExited("p-" + item.Id, 1); // after the queue was saved, before the file is the successor's
        Assert.False(donor.Store.Flush());
        Assert.False(donor.Store.HoldWrites());

        FileTakesWritesAgain();
        donor.SetPaused("c", true); // nothing is held: the next write carries it
        Assert.Equal(BacklogStates.Finished, new BacklogStore(Db).Get(item.Id)!.State);
        Assert.True(donor.Store.HoldWrites());
    }

    [Fact]
    public async Task What_the_other_daemon_changed_is_told_before_the_loop_runs_and_a_failing_listener_does_not_stop_it()
    {
        var donor = NewService(Db);
        var successor = NewService(Db, instance: "daemon-2");
        successor.Hold();
        var item = Add(donor, "a");
        Assert.True(await donor.FreezeAsync(TestTimeouts.Hang));
        Assert.True(donor.Store.HoldWrites());
        donor.Store.LetGo();

        bool? frozen = null;
        successor.Changed = i =>
        {
            if (i.Id == item.Id) frozen ??= successor.IsFrozen;
            throw new InvalidOperationException("a listener failed");
        };
        successor.ResumeAfterHandover();
        Assert.True(frozen);
        Assert.False(successor.IsFrozen);
        await successor.ServingAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public async Task A_file_a_successor_could_not_open_at_its_start_is_read_when_it_has_the_terminals()
    {
        var donor = NewService(Db);
        var item = Add(donor, "a");
        Sql("PRAGMA user_version = 99");
        var successor = NewService(Db, instance: "daemon-2");
        successor.Hold();
        Assert.False(successor.Store.IsPersistent);
        Assert.True(successor.Store.SaveAll()); // it holds nothing
        Sql($"PRAGMA user_version = {BacklogStore.SchemaVersion}");
        var asked = successor.ServingAsync(CancellationToken.None);
        Assert.False(asked.IsCompleted);

        successor.ResumeAfterHandover();
        await asked.WaitAsync(TestTimeouts.Hang);
        Assert.True(successor.Store.IsPersistent);
        Assert.NotNull(successor.Store.Get(item.Id));
    }

    [Fact]
    public void A_backlog_whose_file_never_opened_is_not_handed_over_while_it_holds_something()
    {
        _ = new BacklogStore(Db);
        Sql("PRAGMA user_version = 99");
        var s = NewService(Db);
        Assert.True(s.Store.SaveAll());
        s.Store.Put(new BacklogItem { Id = "bl_1", Project = "a", ProjectName = "A", Agent = BacklogAgents.Claude, Title = "t", Prompt = "do it" });
        Assert.False(s.Store.SaveAll());
    }

    /// <summary>The disk is full, say: every write to the items fails, and reading goes on.</summary>
    private void FileTakesNothing() =>
        Sql("CREATE TRIGGER full_i BEFORE INSERT ON items BEGIN SELECT RAISE(ABORT, 'no'); END;" +
            "CREATE TRIGGER full_u BEFORE UPDATE ON items BEGIN SELECT RAISE(ABORT, 'no'); END;" +
            "CREATE TRIGGER full_d BEFORE DELETE ON items BEGIN SELECT RAISE(ABORT, 'no'); END;" +
            "CREATE TRIGGER full_m BEFORE INSERT ON meta BEGIN SELECT RAISE(ABORT, 'no'); END;");

    private void FileTakesWritesAgain() => Sql("DROP TRIGGER full_i; DROP TRIGGER full_u; DROP TRIGGER full_d; DROP TRIGGER full_m;");

    [Fact]
    public async Task What_somebody_asks_for_is_refused_when_it_cannot_be_saved_and_nothing_has_changed()
    {
        const BacklogService.Outcome notSaved = BacklogService.Outcome.NotSaved;
        var s = NewService(Db, maxRunning: 1);
        var ended = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        s.OnExited("p-" + ended.Id, 1);
        var first = Add(s, "a");
        var second = Add(s, "a");
        var told = new List<string>();
        s.Changed = i => told.Add(i.Id);
        s.Removed = told.Add;
        string Now() => string.Join("\n", s.Store.List().OrderBy(i => i.Id).Select(i => System.Text.Json.JsonSerializer.Serialize(i)))
            + s.Pause.Global + string.Join(",", s.Pause.Projects);
        var before = Now();
        FileTakesNothing();

        Assert.Equal((notSaved, null), s.Add(new BacklogService.AddRequest("a", "A", BacklogAgents.Claude, "more", null, null, BacklogPriority.Normal, null, null, null)));
        Assert.Equal(notSaved, s.Remove(first.Id));
        Assert.False(s.RemoveQueued(first.Id, "gone"));
        Assert.Equal(notSaved, s.Reorder(new(second.Id, first.Id, null)).Outcome);
        Assert.Equal(notSaved, s.Update(first.Id, BacklogPriority.Urgent, "other", null).Outcome);
        Assert.Equal(notSaved, s.Retry(ended.Id).Outcome);
        Assert.Equal(notSaved, s.SetPaused(null, true));
        Assert.Equal(notSaved, s.SetPaused("a", true));
        Assert.Equal((notSaved, 0), s.ClearEnded(null));
        Assert.Equal(before, Now());
        Assert.Empty(told);
        Assert.StartsWith("Can't save the backlog: ", s.NotSavedText);

        // What was refused is not made later either.
        FileTakesWritesAgain();
        s.Store.Flush();
        Assert.Equal(before, Now());
        var onDisk = new BacklogStore(Db);
        Assert.Equal(s.Store.List().Select(i => (i.Id, i.State, i.Priority, i.Rank)).OrderBy(i => i.Id),
            onDisk.List().Select(i => (i.Id, i.State, i.Priority, i.Rank)).OrderBy(i => i.Id));
        Assert.False(onDisk.Pause.Global);
        Assert.Equal(BacklogService.Outcome.Done, s.Remove(first.Id));
        Assert.Null(s.Store.SaveError);
    }

    /// <summary>Forgotten here and not in the file, an import would come back with the file, or be pulled anew.</summary>
    [Fact]
    public void Ended_items_over_the_limit_stay_while_nothing_can_be_saved()
    {
        var s = NewService(Db);
        var item = Add(s, "a");
        var ended = _time.GetUtcNow().UtcDateTime;
        s.Store.Put(Enumerable.Range(0, BacklogService.MaxEnded).Select(n => item with { Id = "old" + n, State = BacklogStates.Finished, EndedAt = ended })
            .Append(item with { Id = "r1", State = BacklogStates.Running, ProcessId = "p-r1" })
            .Append(item with { Id = "r2", State = BacklogStates.Running, ProcessId = "p-r2" }).ToArray());
        int Ended() => s.List().Count(i => i.State == BacklogStates.Finished);
        FileTakesNothing();

        _time.Advance(TimeSpan.FromMinutes(1));
        s.OnExited("p-r1", 0);
        Assert.Equal(BacklogService.MaxEnded + 1, Ended());

        FileTakesWritesAgain();
        s.Store.Flush();
        s.OnExited("p-r2", 0);
        Assert.Equal(BacklogService.MaxEnded, Ended());
        Assert.Equal(2, s.List().Count(i => i.Id is "r1" or "r2")); // the oldest went
    }

    [Fact]
    public async Task Nothing_starts_that_cannot_be_recorded_and_it_starts_when_saving_works_again()
    {
        var s = NewService(Db);
        var item = Add(s, "a");
        var states = 0;
        s.StateChanged = () => states++;
        FileTakesNothing();

        await s.TickAsync(CancellationToken.None);
        Assert.Empty(_started);
        var queued = s.Store.Get(item.Id)!;
        Assert.Equal((BacklogStates.Queued, 0), (queued.State, queued.Attempts));
        Assert.Equal((BacklogWaits.NotSaved, s.Store.SaveError), s.WaitOf(queued));
        Assert.Equal(s.Store.SaveError, s.CapacityNow().Text);
        Assert.True(states > 0); // a window shows why, without asking

        FileTakesWritesAgain();
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([item.Id], _started);
        Assert.Null(s.CapacityNow().Text);
        Assert.Equal(BacklogStates.Running, new BacklogStore(Db).Get(item.Id)!.State);
    }

    [Fact]
    public async Task A_start_the_file_never_heard_of_is_not_made_again_by_the_next_daemon()
    {
        var s = NewService(Db);
        var item = Add(s, "a");
        // The disk fills up while the terminal opens: that it runs is not saved.
        _startResult = i => { FileTakesNothing(); return BacklogStartResult.Started("p-" + i.Id); };
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, s.Store.Get(item.Id)!.State);
        Assert.Equal(BacklogStates.Starting, new BacklogStore(Db).Get(item.Id)!.State);

        // Killed, and its terminals with it.
        _live.Clear();
        _startResult = null;
        FileTakesWritesAgain();
        var next = NewService(Db, instance: "daemon-2");
        await next.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, next.Store.Get(item.Id)!.State); // its terminal may still be handed over
        _time.Advance(BacklogService.AdoptionGrace);
        await next.TickAsync(CancellationToken.None);
        Assert.Equal([item.Id], _started); // once
        var over = next.Store.Get(item.Id)!;
        Assert.Equal(BacklogStates.Finished, over.State);
        Assert.StartsWith("interrupted", over.Reason);
        Assert.Equal(BacklogService.Outcome.Done, next.Retry(item.Id).Outcome); // the user's to decide
        await next.TickAsync(CancellationToken.None);
        Assert.Equal([item.Id, item.Id], _started);
    }

    /// <summary>Terminals can outlive the daemon that opened them: the item goes on under the next one, with the terminal it was given.</summary>
    [Fact]
    public async Task An_agent_whose_start_was_not_saved_is_found_again_when_its_terminal_outlived_the_daemon()
    {
        var s = NewService(Db);
        var item = Add(s, "a");
        _startResult = i => { FileTakesNothing(); return BacklogStartResult.Started(i.ProcessId!); };
        await s.TickAsync(CancellationToken.None);
        FileTakesWritesAgain();

        var next = NewService(Db, instance: "daemon-2");
        _time.Advance(BacklogService.AdoptionGrace);
        await next.TickAsync(CancellationToken.None);
        var goesOn = next.Store.Get(item.Id)!;
        Assert.Equal((BacklogStates.Running, s.Store.Get(item.Id)!.ProcessId), (goesOn.State, goesOn.ProcessId));
        Assert.Equal([item.Id], _started);
        next.OnExited(goesOn.ProcessId!, 0);
        Assert.Equal((BacklogStates.Finished, 0), (next.Store.Get(item.Id)!.State, next.Store.Get(item.Id)!.ExitCode));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_start_that_fails_after_its_terminal_opened_is_not_made_again(bool overAlready)
    {
        var s = NewService(Db);
        var item = Add(s, "a");
        s.Start = (i, _, _, _) =>
        {
            _started.Add(i.Id);
            if (overAlready) s.OnExited(i.ProcessId!, 3);
            else _live.Add(i.ProcessId!);
            throw new IOException("told nobody");
        };
        await s.TickAsync(CancellationToken.None);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([item.Id], _started);
        var now = s.Store.Get(item.Id)!;
        Assert.Equal(overAlready ? (BacklogStates.Finished, 3) : (BacklogStates.Running, null), (now.State, now.ExitCode));
    }

    [Fact]
    public async Task A_start_cut_short_before_its_terminal_leaves_no_worktree_in_the_way_of_the_next()
    {
        var worktrees = new StrictWorktrees(_root);
        var s = NewService(Db);
        s.Worktrees = worktrees;
        Add(s, "a");
        var second = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        // What the file says of a daemon killed between the worktree and the terminal.
        s.Store.Put(s.Store.Get(second.Id)! with
        {
            State = BacklogStates.Starting, ProcessId = null, Worktree = worktrees.Last, WorktreeState = "active",
        });
        _live.Clear();
        _started.Clear();

        var next = NewService(Db, maxRunning: 3, instance: "daemon-2");
        next.Worktrees = worktrees;
        Assert.Equal(BacklogStates.Queued, next.Store.Get(second.Id)!.State);
        await next.TickAsync(CancellationToken.None); // not before the place is free
        await next.CleanupsSettled().WaitAsync(TestTimeouts.Hang);
        await next.TickAsync(CancellationToken.None);
        Assert.Equal([second.Id], _started);
        Assert.Equal((BacklogStates.Running, "active"), (next.Store.Get(second.Id)!.State, next.Store.Get(second.Id)!.WorktreeState));
    }

    /// <summary>As git: a folder that is there already is refused.</summary>
    private sealed class StrictWorktrees(string root) : IBacklogWorktrees
    {
        private readonly FakeWorktrees _inner = new(root);
        public BacklogWorktree? Last;

        public async Task<BacklogWorktree?> CreateAsync(string checkout, string itemId, CancellationToken ct, Func<BacklogWorktree, bool>? record = null, string? at = null)
        {
            if (Directory.Exists(Path.Combine(root, "worktrees", itemId))) throw new InvalidOperationException("the worktree folder already exists");
            Last = await _inner.CreateAsync(checkout, itemId, ct, record, at);
            return Last;
        }

        public Task<string> CleanupAsync(BacklogWorktree worktree, CancellationToken ct)
        {
            Directory.Delete(worktree.Path, recursive: true);
            return _inner.CleanupAsync(worktree, ct);
        }
    }

    [Fact]
    public async Task What_ends_while_a_successor_cannot_read_the_queue_counts_once_it_can()
    {
        var donor = NewService(Db);
        var item = Add(donor, "a");
        var successor = NewService(Db, instance: "daemon-2");
        successor.Hold();
        await donor.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogService.Outcome.Done, donor.SetLanding(item.Id, BacklogLanding.Landed, "p-" + item.Id));
        Assert.True(await donor.FreezeAsync(TestTimeouts.Hang));
        donor.Store.LetGo();
        Sql("PRAGMA user_version = 99");
        successor.ResumeAfterHandover();
        Assert.True(successor.IsUnread);

        _live.Clear();
        _time.Advance(TimeSpan.FromMinutes(1));
        successor.OnExited("p-" + item.Id, 0);
        _time.Advance(BacklogService.AdoptionGrace);
        Sql($"PRAGMA user_version = {BacklogStore.SchemaVersion}");
        await successor.TickAsync(CancellationToken.None);
        Assert.False(successor.IsUnread);
        var over = successor.Store.Get(item.Id)!;
        Assert.Equal((BacklogStates.Finished, 0, null), (over.State, over.ExitCode, over.Reason));
        Assert.Single(successor.Store.Runs());
    }

    [Fact]
    public async Task What_a_successor_sees_of_threads_before_it_can_read_the_file_is_kept_and_wins()
    {
        var donor = NewService(Db);
        var began = _time.GetUtcNow().UtcDateTime;
        var free = new BacklogSlot(BacklogSlotKind.Waiting, "waits", began, began, Finished: false, Free: true);
        donor.KeepRest("unseen", free);
        donor.KeepRest("ended", free);
        donor.KeepRest("rests", free);
        var successor = NewService(Db, instance: "daemon-2");
        successor.Hold();
        Assert.True(await donor.FreezeAsync(TestTimeouts.Hang));
        Assert.True(donor.KeepsRest("rests"));
        donor.Store.LetGo();
        Sql("PRAGMA user_version = 99");
        successor.ResumeAfterHandover();
        Assert.True(successor.IsUnread);

        Assert.Null(successor.RestOf("rests"));
        var seen = free with { SeenAt = began.AddMinutes(1), Free = false };
        successor.KeepRest("rests", seen);
        successor.KeepRest("ended", null);
        Assert.Equal(seen, successor.RestOf("rests")); // its grace goes on from here at the next look
        Assert.False(successor.KeepsRest("rests")); // the file does not say so yet

        Sql($"PRAGMA user_version = {BacklogStore.SchemaVersion}");
        await successor.TickAsync(CancellationToken.None);
        Assert.False(successor.IsUnread);
        Assert.Equal((free, null, seen), (successor.RestOf("unseen"), successor.RestOf("ended"), successor.RestOf("rests")));
        Assert.True(successor.KeepsRest("rests"));
        successor.GiveUp();
        Assert.False(successor.KeepsRest("rests")); // what it sees from now on never reaches the file
    }

    [Fact]
    public async Task What_happens_while_the_file_takes_nothing_does_not_wait_for_it_each_time()
    {
        var s = NewService(Db);
        Add(s, "a");
        Add(s, "b");
        await s.TickAsync(CancellationToken.None);
        FileTakesNothing();
        s.OnExited(_live.First(), 0);
        Assert.NotNull(s.Store.SaveError);
        FileTakesWritesAgain();
        s.OnExited(_live.Last(), 0); // the file would take it, and is not asked
        Assert.NotNull(s.Store.SaveError);
        Assert.All(new BacklogStore(Db).List(), i => Assert.Equal(BacklogStates.Running, i.State));

        await s.TickAsync(CancellationToken.None);
        Assert.Null(s.Store.SaveError);
        Assert.All(new BacklogStore(Db).List(), i => Assert.Equal(BacklogStates.Finished, i.State));
    }

    [Fact]
    public async Task No_terminal_opens_before_that_is_saved_and_a_start_that_failed_leaves_nothing_of_it()
    {
        var s = NewService(Db);
        var item = Add(s, "a");
        // The first save of the start works, the one just before the terminal does not.
        s.Claim = (_, _) => { FileTakesNothing(); return Task.FromResult(BacklogClaim.None); };
        await s.TickAsync(CancellationToken.None);
        Assert.Empty(_started);
        var waits = s.Store.Get(item.Id)!;
        Assert.Equal((BacklogStates.Queued, 0, null), (waits.State, waits.Attempts, waits.ProcessId));
        Assert.Equal(BacklogWaits.NotSaved, s.WaitOf(waits).Wait);

        FileTakesWritesAgain();
        s.Claim = null;
        _startResult = _ => BacklogStartResult.Failed("no terminal");
        await s.TickAsync(CancellationToken.None);
        var failed = new BacklogStore(Db).Get(item.Id)!;
        Assert.Equal((BacklogStates.Queued, null, null), (failed.State, failed.ProcessId, failed.StartedAt));
    }

    [Fact]
    public async Task A_worktree_is_on_record_before_it_is_made_and_one_that_cannot_be_is_not_made()
    {
        var worktrees = new FakeWorktrees(_root);
        var s = NewService(Db);
        s.Worktrees = worktrees;
        Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        var second = Add(s, "a");
        s.Claim = (_, _) => { FileTakesNothing(); return Task.FromResult(BacklogClaim.None); };
        await s.TickAsync(CancellationToken.None);
        Assert.Empty(worktrees.Created);
        var waits = s.Store.Get(second.Id)!;
        Assert.Equal((BacklogStates.Queued, 0, null), (waits.State, waits.Attempts, waits.Worktree));
        Assert.Equal(BacklogWaits.NotSaved, s.WaitOf(waits).Wait);

        FileTakesWritesAgain();
        BacklogItem? seen = null;
        s.Claim = null;
        _startResult = i => { seen = new BacklogStore(Db).Get(i.Id); return BacklogStartResult.Started(i.ProcessId!); };
        await s.TickAsync(CancellationToken.None);
        Assert.Equal([second.Id], worktrees.Created);
        Assert.Equal("active", seen!.WorktreeState);
        Assert.Equal(_ranIn[second.Id], seen.Worktree!.Path);
    }

    [Fact]
    public async Task A_worktree_that_was_kept_stays_on_record_when_its_item_starts_again()
    {
        var worktrees = new FakeWorktrees(_root) { CleanupState = "kept: uncommitted changes" };
        var s = NewService(Db);
        s.Worktrees = worktrees;
        var first = Add(s, "a");
        var second = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        s.OnExited("p-" + second.Id, 1);
        await s.CleanupsSettled().WaitAsync(TestTimeouts.Hang);
        var kept = s.Store.Get(second.Id)!.Worktree!;
        Assert.Equal(BacklogService.Outcome.Done, s.Retry(second.Id).Outcome);
        Assert.Equal((kept, "kept: uncommitted changes"), (s.Store.Get(second.Id)!.Worktree, s.Store.Get(second.Id)!.WorktreeState));

        s.OnExited("p-" + first.Id, 0);
        await s.TickAsync(CancellationToken.None);
        var again = new BacklogStore(Db).Get(second.Id)!;
        Assert.Equal((BacklogStates.Running, null), (again.State, again.Worktree));
        Assert.Equal([new BacklogKeptWorktree(kept, "kept: uncommitted changes")], again.KeptWorktrees!);

        // Its folder still stands for the checkout behind it.
        s.ProjectRoot = _ => kept.Path;
        var third = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(Checkout("a"), s.Store.Get(third.Id)!.Checkout);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_item_added_from_a_worktree_that_is_gone_starts_in_the_projects_checkout(bool projectIsHere)
    {
        var s = NewService(Db);
        if (!projectIsHere) s.ProjectRoot = _ => Path.Combine(_root, "never-there");
        var worktree = Path.Combine(_root, "worktrees", "bl-1");
        Directory.CreateDirectory(worktree);
        var item = s.Add(new BacklogService.AddRequest("a", "a", BacklogAgents.Claude, "do it", null, worktree, BacklogPriority.Normal, null, null, null)).Item!;
        Directory.Delete(worktree);

        await s.TickAsync(CancellationToken.None);
        var after = s.Store.Get(item.Id)!;
        if (projectIsHere) Assert.Equal((BacklogStates.Running, Checkout("a")), (after.State, _ranIn[item.Id]));
        else Assert.Equal((BacklogStates.Failed, false), (after.State, _ranIn.ContainsKey(item.Id)));
    }

    [Fact]
    public async Task A_start_nobody_can_be_sure_of_is_not_made_again_and_its_worktree_is_left_alone()
    {
        var worktrees = new FakeWorktrees(_root);
        var capacity = new FakeCapacity();
        var s = NewService(Db);
        s.Worktrees = worktrees;
        Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        s.Capacity = capacity;
        var item = Add(s, "a");
        var tries = 0;
        _startResult = _ => { tries++; return BacklogStartResult.Unsure("start-unsure: nobody knows"); };
        await s.TickAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromHours(1));
        await s.TickAsync(CancellationToken.None);
        await s.CleanupsSettled().WaitAsync(TestTimeouts.Hang);
        Assert.Equal(1, tries);
        var over = new BacklogStore(Db).Get(item.Id)!;
        Assert.Equal((BacklogStates.Failed, "start-unsure: nobody knows"), (over.State, over.Reason));
        Assert.NotNull(over.EndedAt);
        Assert.StartsWith("kept: ", over.WorktreeState);
        Assert.Empty(worktrees.CleanedUp);
        Assert.Single(capacity.Released);
    }

    [Fact]
    public async Task The_end_of_another_run_is_told_at_once_while_an_item_starts_and_its_own_after_its_start()
    {
        var s = NewService(Db);
        var other = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        var item = Add(s, "b");
        var told = new List<(string Id, string State)>();
        s.Changed = i => told.Add((i.Id, i.State));
        _startResult = i =>
        {
            s.OnExited("p-" + other.Id, 0);
            Assert.Equal(BacklogStates.Finished, s.Store.Get(other.Id)!.State);
            s.OnExited(i.ProcessId!, 3);
            return BacklogStartResult.Started(i.ProcessId!);
        };
        await s.TickAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Finished, 3), (s.Store.Get(item.Id)!.State, s.Store.Get(item.Id)!.ExitCode));
        var own = told.Where(t => t.Id == item.Id).Select(t => t.State).ToList();
        Assert.True(own.IndexOf(BacklogStates.Running) >= 0 && own.IndexOf(BacklogStates.Running) < own.IndexOf(BacklogStates.Finished), string.Join(",", own));
    }

    [Fact]
    public async Task A_booking_is_given_back_when_its_agent_was_over_before_it_was_bound()
    {
        var capacity = new FakeCapacity();
        var s = NewService(Db);
        s.Capacity = capacity;
        Add(s, "a");
        _startResult = i => { s.OnExited(i.ProcessId!, 0); return BacklogStartResult.Started(i.ProcessId!); };
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(["backlog-agent-ended"], capacity.Released);
    }

    [Fact]
    public async Task A_file_that_went_away_is_made_again_with_everything_by_a_tick()
    {
        var s = NewService(Db);
        var item = Add(s, "a");
        s.SetPaused("other", true);
        await s.TickAsync(CancellationToken.None);
        LoseTheFile();
        await s.TickAsync(CancellationToken.None);
        var onDisk = new BacklogStore(Db);
        Assert.Equal(BacklogStates.Running, onDisk.Get(item.Id)!.State);
        Assert.Contains("other", onDisk.Pause.Projects);
        Assert.Null(s.Store.SaveError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_change_finds_its_file_gone_or_empty_and_makes_it_again_with_everything(bool gone)
    {
        var s = NewService(Db);
        var first = Add(s, "a");
        LoseTheFile();
        if (!gone) File.WriteAllBytes(Db, []);
        var second = Add(s, "a");
        Assert.Equal(new[] { first.Id, second.Id }.Order(), new BacklogStore(Db).List().Select(i => i.Id).Order());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_that_is_gone_or_empty_when_the_queue_is_taken_over_says_nothing_of_what_was_in_it(bool gone)
    {
        var item = Add(NewService(Db), "a");
        var successor = NewService(Db, instance: "daemon-2");
        successor.Hold();
        LoseTheFile();
        if (!gone) File.WriteAllBytes(Db, []);
        successor.ResumeAfterHandover();
        await successor.TickAsync(CancellationToken.None);
        await successor.TickAsync(CancellationToken.None);
        Assert.Equal(!gone, File.Exists(Db));
        if (!gone) Assert.Equal(0, new FileInfo(Db).Length);
        Assert.Equal("Can't save the backlog: its file is gone", successor.Store.SaveError);
        Assert.Equal(BacklogStates.Queued, successor.Store.Get(item.Id)!.State);
        Assert.Empty(_started);
    }

    /// <summary>A file with some of its tables would pass for an empty backlog, and the memory would never be written to it again.</summary>
    [Fact]
    public void A_file_that_is_made_again_gets_all_of_it_or_nothing()
    {
        var s = NewService(Db);
        var item = Add(s, "a");
        s.SetPaused(null, true);
        LoseTheFile();
        Sql("CREATE TABLE other(a); CREATE INDEX runs ON other(a)"); // its last table cannot be made
        Assert.Equal(BacklogService.Outcome.NotSaved, s.SetPaused("b", true));
        Assert.NotNull(s.Store.SaveError);
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => Sql("SELECT * FROM items"));

        Sql("DROP TABLE other");
        Assert.Equal(BacklogService.Outcome.Done, s.SetPaused("b", true));
        Assert.Null(s.Store.SaveError);
        var onDisk = new BacklogStore(Db);
        Assert.NotNull(onDisk.Get(item.Id));
        Assert.True(onDisk.Pause.Global);
    }

    [Fact]
    public void A_file_that_went_away_just_before_the_successor_may_write_is_made_again_first()
    {
        var donor = NewService(Db);
        var item = Add(donor, "a");
        Assert.True(donor.Store.SaveAll());
        LoseTheFile();
        Assert.True(donor.Store.HoldWrites());
        Assert.NotNull(new BacklogStore(Db).Get(item.Id));
    }

    [Fact]
    public async Task The_folder_of_a_start_nobody_can_be_sure_of_counts_as_taken_until_it_is_retried()
    {
        var worktrees = new FakeWorktrees(_root);
        var s = NewService(Db, maxRunning: 1);
        s.Worktrees = worktrees;
        _startResult = _ => BacklogStartResult.Unsure("start-unsure: nobody knows");
        var unsure = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        Assert.Null(s.Store.Get(unsure.Id)!.Worktree);

        _startResult = null;
        var next = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, s.Store.Get(next.Id)!.State);
        Assert.NotNull(s.Store.Get(next.Id)!.Worktree);

        // Forgetting it would free the folder: only the user's own act on this item does.
        Assert.Equal((BacklogService.Outcome.Done, 0), s.ClearEnded(null));
        Assert.Equal(BacklogService.Outcome.Done, s.Retry(unsure.Id).Outcome);
        Assert.False(new BacklogStore(Db).Get(unsure.Id)!.MayBeRunning);
    }

    private void LoseTheFile()
    {
        foreach (var f in new[] { Db, Db + "-wal", Db + "-shm" }) File.Delete(f);
    }

    [Fact]
    public async Task While_nothing_can_be_saved_no_start_is_tried()
    {
        var s = NewService(Db);
        Add(s, "a");
        Add(s, "b");
        FileTakesNothing();
        Assert.Equal(BacklogService.Outcome.NotSaved, s.SetPaused("other", true));
        var states = 0;
        s.StateChanged = () => states++;
        await s.TickAsync(CancellationToken.None);
        Assert.Empty(_started);
        Assert.Contains(s.List(), i => s.WaitOf(i).Wait == BacklogWaits.NotSaved);
        Assert.True(states > 0);

        FileTakesWritesAgain();
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(2, _started.Count);
    }

    [Fact]
    public async Task A_successor_that_cannot_read_the_file_does_nothing_by_itself_until_it_can()
    {
        var donor = NewService(Db, maxRunning: 1);
        var item = Add(donor, "a");
        var successor = NewService(Db, maxRunning: 1, instance: "daemon-2"); // knows it as queued
        successor.Hold();
        await donor.TickAsync(CancellationToken.None);
        Assert.True(await donor.FreezeAsync(TestTimeouts.Hang));
        donor.Store.LetGo();
        Sql("PRAGMA user_version = 99");

        var loops = 0;
        successor.ResumeAfterHandover(() => loops++);
        await successor.ServingAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang); // it answers, and says why
        await successor.TickAsync(CancellationToken.None);
        Assert.Equal((0, 1), (loops, _started.Count));
        Assert.Equal(BacklogService.Outcome.NotSaved, successor.Remove(item.Id));
        Assert.Equal((BacklogWaits.NotSaved, successor.Store.SaveError), successor.WaitOf(successor.Store.Get(item.Id)!));
        Assert.False(await successor.FreezeAsync(TestTimeouts.Hang)); // nothing to hand over yet

        Sql($"PRAGMA user_version = {BacklogStore.SchemaVersion}");
        await successor.TickAsync(CancellationToken.None);
        Assert.Equal((1, 1), (loops, _started.Count));
        Assert.Equal((BacklogStates.Running, "p-" + item.Id), (successor.Store.Get(item.Id)!.State, successor.Store.Get(item.Id)!.ProcessId));
        Assert.Equal(BacklogStates.Running, new BacklogStore(Db).Get(item.Id)!.State);
    }

    [Theory]
    [InlineData(13, "disk full")]
    [InlineData(5, "another program is using its file")]
    [InlineData(8, "its file is read-only")]
    [InlineData(10, "the disk reports an error")]
    [InlineData(11, "its file is damaged")]
    [InlineData(1, "its file did not take the change")]
    public void Why_nothing_can_be_saved_is_said_in_plain_words(int code, string why) =>
        Assert.Equal(why, BacklogStore.WhyOf(new Microsoft.Data.Sqlite.SqliteException("x", code)));

    [Fact]
    public async Task An_end_the_file_did_not_take_is_written_by_a_later_tick()
    {
        var s = NewService(Db);
        var item = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        FileTakesNothing();
        s.OnExited("p-" + item.Id, 0);
        Assert.Equal(BacklogStates.Finished, s.Store.Get(item.Id)!.State);
        Assert.Equal(BacklogStates.Running, new BacklogStore(Db).Get(item.Id)!.State);

        FileTakesWritesAgain();
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Finished, new BacklogStore(Db).Get(item.Id)!.State);
    }

    [Fact]
    public async Task A_file_that_could_not_be_opened_is_opened_by_a_later_tick()
    {
        var item = Add(NewService(Db), "a");
        Sql("PRAGMA user_version = 99");
        var s = NewService(Db, instance: "daemon-2");
        var told = new List<string>();
        s.Changed = i => told.Add(i.Id);
        Assert.Equal(BacklogService.Outcome.NotSaved, s.SetPaused(null, true));
        await s.TickAsync(CancellationToken.None);
        Assert.Empty(s.Store.List());

        Sql($"PRAGMA user_version = {BacklogStore.SchemaVersion}");
        await s.TickAsync(CancellationToken.None);
        Assert.Contains(item.Id, told);
        Assert.Equal([item.Id], _started);
        Assert.Equal(BacklogService.Outcome.Done, s.SetPaused(null, true));
    }

    /// <summary>A file made anew holds nothing, which does not mean the queue is empty.</summary>
    [Fact]
    public async Task A_file_that_was_lost_is_made_again_with_what_is_in_memory()
    {
        var s = NewService(Db);
        s.SetPaused(null, true);
        var item = Add(s, "a");
        Assert.True(await s.FreezeAsync(TestTimeouts.Hang));
        foreach (var table in new[] { "items", "sources", "runs", "meta" }) Sql($"DROP TABLE {table}");
        s.ResumeAfterHandover();

        Assert.Null(s.Store.SaveError);
        var onDisk = new BacklogStore(Db);
        Assert.NotNull(onDisk.Get(item.Id));
        Assert.True(onDisk.Pause.Global);
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_after_a_failed_hand_over_is_read_by_a_later_tick()
    {
        var s = NewService(Db);
        s.SetPaused(null, true);
        var item = Add(s, "a");
        Assert.True(await s.FreezeAsync(TestTimeouts.Hang));
        Sql("PRAGMA user_version = 99");
        s.ResumeAfterHandover();
        Assert.NotNull(s.Store.Get(item.Id));
        Assert.Equal(BacklogService.Outcome.NotSaved, s.Remove(item.Id));

        Sql($"PRAGMA user_version = {BacklogStore.SchemaVersion}");
        await s.TickAsync(CancellationToken.None);
        Assert.Null(s.Store.SaveError);
        Assert.Equal(BacklogService.Outcome.Done, s.Remove(item.Id));
    }

    [Fact]
    public async Task An_item_queued_again_does_not_start_while_its_last_worktree_is_being_removed()
    {
        var worktrees = new SlowWorktrees(_root);
        var s = NewService(Db, maxRunning: 3);
        s.Worktrees = worktrees;
        Add(s, "a");
        var second = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        s.OnExited("p-" + second.Id, 1);
        s.Store.Put(s.Store.Get(second.Id)! with { State = BacklogStates.Queued, NotBefore = null });
        var before = _started.Count;
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(before, _started.Count);

        worktrees.Cleaned.SetResult("removed");
        await s.CleanupsSettled().WaitAsync(TestTimeouts.Hang);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(before + 1, _started.Count);
    }

    private sealed class SlowWorktrees(string root) : IBacklogWorktrees
    {
        private readonly FakeWorktrees _inner = new(root);
        public readonly TaskCompletionSource<string> Cleaned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Asked;
        public Task<BacklogWorktree?> CreateAsync(string checkout, string itemId, CancellationToken ct, Func<BacklogWorktree, bool>? record = null, string? at = null) => _inner.CreateAsync(checkout, itemId, ct, record, at);
        public Task<string> CleanupAsync(BacklogWorktree worktree, CancellationToken ct)
        {
            Interlocked.Increment(ref Asked);
            return Cleaned.Task;
        }
    }

    [Fact]
    public async Task A_freeze_called_off_by_a_slow_cleanup_does_not_start_that_cleanup_again()
    {
        var worktrees = new SlowWorktrees(_root);
        var s = NewService(Db, maxRunning: 3);
        s.Worktrees = worktrees;
        Add(s, "a");
        var second = Add(s, "a");
        await s.TickAsync(CancellationToken.None);
        s.OnExited("p-" + second.Id, 0);

        Assert.False(await s.FreezeAsync(TimeSpan.FromMilliseconds(20)));
        worktrees.Cleaned.SetResult("removed");
        await s.CleanupsSettled().WaitAsync(TestTimeouts.Hang);
        Assert.Equal(1, worktrees.Asked);
        Assert.Equal("removed", s.Store.Get(second.Id)!.WorktreeState);
        Assert.True(await s.FreezeAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task An_item_waiting_for_room_gives_up_its_place_to_a_freeze_and_it_is_no_failed_try()
    {
        var s = NewService(Db);
        s.Capacity = new FakeCapacity { Room = new TaskCompletionSource<IBacklogGrant?>().Task };
        var item = Add(s, "a");
        var tick = s.TickAsync(CancellationToken.None);

        Assert.True(await s.FreezeAsync(TestTimeouts.Hang));
        await tick.WaitAsync(TestTimeouts.Hang);
        var queued = s.Store.Get(item.Id)!;
        Assert.Equal((BacklogStates.Queued, item.Attempts), (queued.State, queued.Attempts));
        Assert.Empty(_started);
    }

    [Fact]
    public async Task An_item_that_ends_during_the_hand_over_is_recorded_here_and_cleaned_up_by_the_daemon_that_serves_next()
    {
        var here = new FakeWorktrees(_root);
        var there = new FakeWorktrees(_root);
        var donor = NewService(Db, maxRunning: 3);
        donor.Worktrees = here;
        Add(donor, "a");
        var second = Add(donor, "a");
        await donor.TickAsync(CancellationToken.None);
        var successor = NewService(Db, maxRunning: 3, instance: "daemon-2"); // reads the file before the item ends
        successor.Worktrees = there;
        successor.Hold();

        Assert.True(await donor.FreezeAsync(TestTimeouts.Hang));
        donor.OnExited("p-" + second.Id, 0);
        await donor.CleanupsSettled();
        Assert.Empty(here.CleanedUp);

        successor.ResumeAfterHandover();
        await successor.CleanupsSettled();
        Assert.Equal(BacklogStates.Finished, successor.Store.Get(second.Id)!.State);
        Assert.Equal([donor.Store.Get(second.Id)!.Worktree!.Path], there.CleanedUp);
        Assert.Equal("removed", new BacklogStore(Db).Get(second.Id)!.WorktreeState);
    }

    [Fact]
    public async Task The_successor_goes_on_from_what_the_file_says_now_and_not_from_what_it_read_at_its_start()
    {
        var donor = NewService(Db, maxRunning: 1);
        var starts = Add(donor, "a");
        var goes = Add(donor, "b");
        var successor = NewService(Db, maxRunning: 1, instance: "daemon-2");
        successor.Hold();
        var told = new List<string>();
        successor.Changed = i => told.Add(i.Id);
        successor.Removed = id => told.Add("-" + id);

        await donor.TickAsync(CancellationToken.None);
        Assert.True(donor.Store.Remove(goes.Id));
        donor.SetPaused("c", true);
        Assert.True(await donor.FreezeAsync(TestTimeouts.Hang));
        donor.Store.LetGo();

        successor.ResumeAfterHandover();
        await successor.TickAsync(CancellationToken.None);
        Assert.Equal([starts.Id], _started); // once, by the donor
        Assert.Equal((BacklogStates.Running, "p-" + starts.Id), (successor.Store.Get(starts.Id)!.State, successor.Store.Get(starts.Id)!.ProcessId));
        Assert.Null(successor.Store.Get(goes.Id));
        Assert.Contains("c", successor.Pause.Projects);
        Assert.Contains(starts.Id, told);
        Assert.Contains("-" + goes.Id, told);

        // The file is the successor's: what the old daemon still does reaches nothing.
        donor.OnExited("p-" + starts.Id, 1);
        Assert.Equal(BacklogStates.Running, new BacklogStore(Db).Get(starts.Id)!.State);
    }
}
