using BeagleTerm.SessionServer.Backlog;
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
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bt-backlog-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
    private readonly List<string> _started = [];
    private readonly HashSet<string> _live = [];
    private Func<BacklogItem, BacklogStartResult>? _startResult;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Db => Path.Combine(_root, "backlog.db");

    private BacklogService NewService(string? path = null, int maxRunning = 2, string instance = "daemon-1")
    {
        var service = new BacklogService(new BacklogStore(path), _time, maxRunning)
        {
            NudgeOnChange = false,
            InstanceId = instance,
            IsLive = pid => _live.Contains(pid),
        };
        service.Start = (item, title, ct) =>
        {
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

    private static BacklogItem Add(BacklogService s, string project, string prompt = "do it", string priority = BacklogPriority.Normal) =>
        s.Add(new BacklogService.AddRequest(project, project.ToUpperInvariant(), BacklogAgents.Claude, prompt, null, null, priority, null, null, null))!;

    private sealed class FakeCapacity : IBacklogCapacity
    {
        public string State = BacklogRoom.Free;
        public readonly List<string> Bound = [];
        public readonly List<string> Released = [];
        public string Name => "fake";
        public BacklogRoom Check(BacklogItem item) => new(State, State == BacklogRoom.Full ? "2 of 2 slots busy" : null);
        public Task<IBacklogGrant?> AcquireAsync(BacklogItem item, CancellationToken ct) => Task.FromResult<IBacklogGrant?>(new Grant(this));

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

        var (outcome, moved) = s.Reorder(low.Id, beforeId: urgent.Id, position: null);
        Assert.Equal(BacklogService.Outcome.Done, outcome);
        Assert.Equal(BacklogPriority.Urgent, moved!.Priority);
        Assert.Equal([low.Id, urgent.Id, normal.Id], BacklogOrder.WithinProject(s.List()).Select(i => i.Id));

        await s.TickAsync(CancellationToken.None);
        Assert.Equal([low.Id], _started);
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
    public async Task The_queue_and_the_pause_switches_survive_a_restart_and_what_a_restart_cut_off_is_settled()
    {
        var first = NewService(Db, maxRunning: 1, instance: "daemon-1");
        var running = Add(first, "a");
        await first.TickAsync(CancellationToken.None);
        var queued = Add(first, "b", prompt: "second task");
        var starting = Add(first, "c");
        first.Store.Put(first.Store.Get(starting.Id)! with { State = BacklogStates.Starting });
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

    [Fact]
    public void A_newer_schema_is_left_alone_and_the_backlog_runs_in_memory()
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
}
