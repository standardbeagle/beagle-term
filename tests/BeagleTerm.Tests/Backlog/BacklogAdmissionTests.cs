using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Tests.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>What this host's processor lets start (<see cref="BacklogCpuRoom"/>). The order of the steps is statewalk model <c>backlog-admission</c>'s.</summary>
public sealed class BacklogAdmissionTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("backlog-admission");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2027, 1, 2, 8, 0, 0, TimeSpan.Zero));
    private readonly List<string> _started = [];
    private readonly Dictionary<string, TimeSpan> _used = [];
    private HostCpuReading _cpu = new(Pressure: 10, FreeCores: 8, Cores: 8);

    public void Dispose() => _temp.Dispose();

    private BacklogService NewService(bool plansFirst = false, bool measures = true, string? db = null)
    {
        var s = new BacklogService(new BacklogStore(db), _time, maxRunning: 64, plansFirst)
        {
            NudgeOnChange = false,
            InstanceId = "daemon-1",
            ReadCpu = measures ? () => _cpu : null,
            CpuUsedBy = pid => _used.TryGetValue(pid, out var used) ? used : null,
            AgentUse = new BacklogAgentUse(Path.Combine(_temp.Path, "use.json")),
            ProjectRoot = project => Directory.CreateDirectory(Path.Combine(_temp.Path, project)).FullName,
        };
        s.IsLive = pid => _started.Contains(pid[2..]);
        s.Start = (item, _, _, _) =>
        {
            _started.Add(item.Id);
            return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
        };
        return s;
    }

    /// <summary>Each in a project of its own: two in one folder outside git would wait for each other.</summary>
    private BacklogItem Add(BacklogService s, string project, string priority = BacklogPriority.Low)
    {
        _time.Advance(TimeSpan.FromMilliseconds(1));
        return s.Add(new BacklogService.AddRequest(project, project, BacklogAgents.Claude, "do it", null, null, priority, null, null, null)).Item!;
    }

    private static Task Tick(BacklogService s) => s.TickAsync(CancellationToken.None);

    private static (string?, string?)[] Waits(BacklogService s) => [.. s.Store.List().Where(i => i.IsWaiting).Select(i => s.WaitOf(i)).Distinct()];

    [Fact]
    public async Task Thirty_low_ones_unblocked_at_once_wait_for_a_busy_machine_and_then_start_one_after_the_other()
    {
        _cpu = new(Pressure: 65, FreeCores: 0.5, Cores: 8);
        var s = NewService();
        for (var i = 0; i < 30; i++) Add(s, $"p{i}");

        await Tick(s);
        Assert.Empty(_started);
        Assert.Equal([(BacklogWaits.Capacity, BacklogCpuRoom.ShortText)], Waits(s));

        // Under the upper level, and not yet under the lower one.
        _cpu = new(Pressure: 30, FreeCores: 3.2, Cores: 8);
        await Tick(s);
        Assert.Empty(_started);

        for (var n = 1; n <= 30; n++)
        {
            _cpu = new(Pressure: 20, FreeCores: 3.2, Cores: 8);
            await Tick(s);
            await Tick(s);
            Assert.Equal(n, _started.Count);
            if (n < 30) Assert.Equal([(BacklogWaits.Capacity, BacklogCpuRoom.IdleText)], Waits(s));
            _time.Advance(BacklogCpuRoom.YoungFor);
        }
    }

    [Fact]
    public async Task What_the_user_starts_starts_and_what_an_agent_puts_first_waits()
    {
        _cpu = new(Pressure: 90, FreeCores: 0, Cores: 8);
        var s = NewService();
        var (byAgent, byUser) = (Add(s, "a", BacklogPriority.High), Add(s, "b"));
        s.Store.Put(s.Store.Get(byAgent.Id)! with { StartAskedAt = _time.GetUtcNow().UtcDateTime });
        s.Store.Put(s.Store.Get(byUser.Id)! with { StartAskedAt = _time.GetUtcNow().UtcDateTime, StartAskedByUser = true });

        await Tick(s);

        Assert.Equal([byUser.Id], _started);
        Assert.Equal((BacklogWaits.Capacity, BacklogCpuRoom.ShortText), s.WaitOf(s.Store.Get(byAgent.Id)!));
        Assert.Equal(BacklogCpuRoom.ShortText, s.NoRoom);
    }

    [Fact]
    public async Task A_low_one_that_waits_for_idle_time_holds_nobody_else_back()
    {
        _cpu = new(Pressure: 30, FreeCores: 6, Cores: 8);
        var s = NewService();
        await Tick(s); // between the levels at its first look: as if starts had stopped
        Assert.Equal(BacklogCpuRoom.ShortText, s.NoRoom);
        _cpu = _cpu with { Pressure = 20 };
        await Tick(s);
        _cpu = _cpu with { Pressure = 30 };
        var low = Add(s, "a");
        s.Store.Put(s.Store.Get(low.Id)! with { StartAskedAt = _time.GetUtcNow().UtcDateTime }); // an agent put it first
        var normal = Add(s, "b", BacklogPriority.Normal);

        await Tick(s);

        Assert.Equal([normal.Id], _started);
        Assert.Equal((BacklogWaits.Capacity, BacklogCpuRoom.IdleText), s.WaitOf(s.Store.Get(low.Id)!));
        Assert.Null(s.NoRoom); // another host may send something better
    }

    [Fact]
    public async Task A_chat_thread_starts_under_pressure_and_counts_as_one_that_just_started()
    {
        _cpu = new(Pressure: 90, FreeCores: 0, Cores: 8);
        var s = NewService();
        await Tick(s);
        Assert.Null(s.TryTake("message"));
        s.HandOver("message", "thread");

        _cpu = new(Pressure: 10, FreeCores: 1.5, Cores: 8);
        var item = Add(s, "a", BacklogPriority.Normal);
        await Tick(s);
        Assert.Empty(_started);

        s.Free("thread");
        await Tick(s);
        Assert.Equal([item.Id], _started);
    }

    [Fact]
    public async Task A_host_that_does_not_say_how_busy_it_is_starts_as_before()
    {
        var s = NewService(measures: false);
        for (var i = 0; i < 5; i++) Add(s, $"p{i}");
        await Tick(s);
        Assert.Equal(5, _started.Count);
    }

    [Fact]
    public async Task What_agents_use_is_learned_from_one_that_ran_long_enough_and_kept()
    {
        var s = NewService();
        var item = Add(s, "a", BacklogPriority.Normal);
        await Tick(s);
        _used["p-" + item.Id] = TimeSpan.FromMinutes(45);
        await Tick(s);
        Assert.Equal(BacklogAgentUse.StartValue, s.AgentUse.Cores);

        _time.Advance(BacklogService.LearnedAfter); // three cores on average
        await Tick(s);
        await Tick(s);

        var learned = BacklogAgentUse.StartValue + BacklogAgentUse.Share * (3 - BacklogAgentUse.StartValue);
        if (Environment.ProcessorCount < 2) learned = 1;
        Assert.Equal(learned, s.AgentUse.Cores, 6);
        Assert.Equal(learned, new BacklogAgentUse(Path.Combine(_temp.Path, "use.json")).Cores, 6);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"Cores\": 1e999}")]
    [InlineData("null")]
    public void A_use_file_nobody_understands_counts_as_none(string text)
    {
        var path = Path.Combine(_temp.Path, "use.json");
        File.WriteAllText(path, text);
        Assert.Equal(BacklogAgentUse.StartValue, new BacklogAgentUse(path).Cores);
    }

    [Fact]
    public async Task An_agent_that_was_reopened_just_now_counts_as_young()
    {
        _cpu = new(Pressure: 10, FreeCores: 1.5, Cores: 8);
        var s = NewService();
        var old = Add(s, "a", BacklogPriority.Normal);
        await Tick(s);
        _time.Advance(TimeSpan.FromHours(1));
        s.Store.Put(s.Store.Get(old.Id)! with { Reopened = true, ReopenedAt = _time.GetUtcNow().UtcDateTime });
        Add(s, "b", BacklogPriority.Normal);

        await Tick(s);
        Assert.Equal([old.Id], _started);
        _time.Advance(BacklogCpuRoom.YoungFor);
        await Tick(s);
        Assert.Equal(2, _started.Count);
    }

    [Fact]
    public async Task What_the_user_started_is_tried_again_under_pressure()
    {
        _cpu = new(Pressure: 90, FreeCores: 0, Cores: 8);
        var s = NewService();
        var opens = s.Start!;
        s.Start = (_, _, _, _) => Task.FromResult(BacklogStartResult.Failed("no terminal"));
        var item = Add(s, "a");
        s.Store.Put(s.Store.Get(item.Id)! with { StartAskedAt = _time.GetUtcNow().UtcDateTime, StartAskedByUser = true });
        await Tick(s);
        Assert.Equal(BacklogStates.Queued, s.Store.Get(item.Id)!.State);

        s.Start = opens;
        _time.Advance(TimeSpan.FromMinutes(10));
        await Tick(s);
        Assert.Equal([item.Id], _started);
    }

    [Fact]
    public async Task A_full_disk_is_said_and_not_what_the_processor_was_like_before_it()
    {
        _cpu = new(Pressure: 90, FreeCores: 0, Cores: 8);
        var db = Path.Combine(_temp.Path, "backlog.db");
        using var s = NewService(db: db);
        var item = Add(s, "a");
        await Tick(s);
        Assert.Equal(BacklogCpuRoom.ShortText, s.WaitOf(item).Text);

        using (var full = new SqliteConnection($"Data Source={db};Pooling=False"))
        {
            full.Open();
            using var cmd = full.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER full_i BEFORE INSERT ON items BEGIN SELECT RAISE(ABORT, 'no'); END;"
                + "CREATE TRIGGER full_u BEFORE UPDATE ON items BEGIN SELECT RAISE(ABORT, 'no'); END;";
            cmd.ExecuteNonQuery();
        }
        s.Store.Put(s.Store.Get(item.Id)! with { Title = "b" });
        await Tick(s);

        Assert.NotNull(s.Store.SaveError);
        Assert.Equal((BacklogWaits.NotSaved, s.Store.SaveError), s.WaitOf(s.Store.Get(item.Id)!));
    }

    private sealed class NoWriter : IPlanWriter
    {
        public Task<PlanAnswer> WriteAsync(PlanRequest request, string folder, string commit, CancellationToken ct) => throw new NotSupportedException();
        public Task<OverviewAnswer> LookOverAsync(OverviewRequest request, string folder, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task An_item_nobody_plans_for_want_of_cpu_says_so()
    {
        _cpu = new(Pressure: 90, FreeCores: 0, Cores: 8);
        var s = NewService(plansFirst: true);
        s.PlanWriter = new NoWriter();
        var item = Add(s, "a");
        await Tick(s);
        Assert.False(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal(BacklogCpuRoom.ShortText, s.CpuWaitOfPlan(s.Store.Get(item.Id)!));
        _cpu = new(Pressure: 10, FreeCores: 8, Cores: 8);
        await Tick(s);
        Assert.Null(s.CpuWaitOfPlan(s.Store.Get(item.Id)!));
    }

    [Fact]
    public void A_look_that_fails_holds_nothing_back_and_ends_no_stop()
    {
        var stopped = BacklogCpuRoom.Of(BacklogCpuRoom.Open, new(45, 0, 8), BacklogCpuLimits.Default, 0, 1);
        foreach (var unknown in new[] { null, new HostCpuReading(null, 8, 8) })
        {
            var blind = BacklogCpuRoom.Of(stopped, unknown, BacklogCpuLimits.Default, 0, 1);
            Assert.Null(blind.Any);
            Assert.Equal(BacklogCpuRoom.ShortText, BacklogCpuRoom.Of(blind, new(35, 8, 8), BacklogCpuLimits.Default, 0, 1).Any);
        }
    }

    private static string Says(BacklogCpuRoom r) => $"{(r.Any is null ? "any" : "")}{(r.Low is null ? "+low" : "")}";

    [Theory]
    [InlineData(39.9, 8.0, 8, 0, false, "any")]      // some pressure: no idle time
    [InlineData(40.0, 8.0, 8, 0, false, "")]
    [InlineData(25.0, 8.0, 8, 0, true, "")]            // stopped, and not under the lower level
    [InlineData(24.9, 8.0, 8, 0, true, "any+low")]
    [InlineData(10.0, 0.0, 8, 0, false, "any")]        // full, and nothing waits for it
    [InlineData(10.0, 2.9, 8, 0, false, "any")]
    [InlineData(10.0, 3.0, 8, 0, false, "any+low")]
    [InlineData(10.0, 6.0, 8, 3, false, "any+low")]    // three young ones take one core each
    [InlineData(10.0, 5.9, 8, 3, false, "any")]
    [InlineData(10.0, 3.9, 8, 3, false, "")]
    [InlineData(10.0, 0.5, 1, 0, false, "any+low")]  // a small machine has clear room too
    [InlineData(null, 1.0, 8, 0, true, "any")]       // no pressure to read (Windows): the cores decide
    [InlineData(null, null, 8, 3, true, "any+low")]
    public void Room(double? pressure, double? free, int cores, int young, bool wasShort, string may) =>
        Assert.Equal(may, Says(BacklogCpuRoom.Of(BacklogCpuRoom.Open with { IsShort = wasShort }, new(pressure, free, cores), BacklogCpuLimits.Default, young, usual: 1)));

    [Fact]
    public void Switched_off_it_holds_nothing_back() =>
        Assert.Equal("any+low", Says(BacklogCpuRoom.Of(BacklogCpuRoom.Unknown, new(100, 0, 8), limits: null, young: 9, usual: 1)));
}
