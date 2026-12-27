using System.Text.Json;
using BeagleTerm.SessionServer.Addons;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Addons;

/// <summary>
/// Recycling (docs/features/services.md): the rules a service declares, which only tman carries out, and what is shown and said of it.
/// Against a fake tman; the values refused are those the real one refuses.
/// </summary>
public sealed class ServiceRecycleTests : IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("bt-service-recycle");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeAddonHost _host;
    private readonly FakeServiceRunner _tman;
    private static readonly RecycleRules Daily = new(After: "24h", Mem: "1g");

    public ServiceRecycleTests()
    {
        _host = new FakeAddonHost(_time);
        _host.Tman = _tman = new FakeServiceRunner(_host, _time) { Recycles = true };
    }

    public void Dispose() => _dir.Dispose();

    private AddonSupervisor NewServer() => new(_host, Path.Combine(_dir.Path, "services.kdl"),
        new AddonStateFile(Path.Combine(_dir.Path, "services-state.json")), _time, SupervisedKind.Service);

    private static AddonEntry Lane(RecycleRules? recycle) => new("lane", "watcher", ["--on"], Recycle: recycle);

    private async Task<AddonView> PassAsync(AddonSupervisor s)
    {
        _time.Advance(AddonSupervisor.RunsEvery);
        await s.ReconcileAsync();
        return Assert.Single((await s.ListAsync()).Addons);
    }

    /// <summary>tman ended the copy that ran and started another, as its record says it.</summary>
    private void Recycle(string reason, int count, ServiceLeak? leak = null)
    {
        var at = _time.GetUtcNow();
        _tman.Set("r1", r => r with
        {
            CopyStartedAt = at + TimeSpan.FromSeconds(1),
            Supervised = new SupervisedRun("running", null, 0, at, null, "bye", "its memory is over", count, new Recycled(at, reason, 900, null), leak),
        });
        _time.Advance(TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("""after="24h" mem="1g" growth="50%" stall="10m" health="curl -fs localhost/up" health-every="30s" health-fails=3 window="02:00-05:00" wait="0" """)]
    [InlineData("""growth="20%" window="23:00-01:00" """)]
    public void Rules_are_read_and_written_back_the_same(string rules)
    {
        var config = AddonConfigFile.Parse($"service \"lane\" {{\n command \"watcher\"\n recycle {rules}\n}}", SupervisedKind.Service);
        Assert.Empty(config.Problems);
        var entry = Assert.Single(config.Entries);
        Assert.NotNull(entry.Recycle);
        var again = Assert.Single(AddonConfigFile.Parse(AddonConfigFile.Format(config.Entries, kind: SupervisedKind.Service), SupervisedKind.Service).Entries);
        Assert.Equal(entry.Recycle, again.Recycle);
        Assert.Equal(entry.Fingerprint, again.Fingerprint);
        Assert.NotEqual(entry.Fingerprint, (entry with { Recycle = null }).Fingerprint);
        // The spawn carries them as a request does.
        Assert.Equal(entry.Recycle, RecycleRules.Read(JsonSerializer.SerializeToElement(entry.Recycle!.Wire())).Rules);
    }

    [Theory]
    [InlineData("recycle after=\"30s\"")]
    [InlineData("recycle after=24")]
    [InlineData("recycle mem=\"lots\"")]
    [InlineData("recycle mem=\"0m\"")]
    [InlineData("recycle growth=\"50\"")]
    [InlineData("recycle health=\" \"")]
    [InlineData("recycle health-every=\"30s\"")]
    [InlineData("recycle mem=\"1g\" window=\"02:00-05:00\"")]
    [InlineData("recycle after=\"24h\" window=\"02:00-02:01\"")]
    [InlineData("recycle after=\"24h\" window=\"23:59-00:00\"")]
    [InlineData("recycle after=\"24h\" window=\"24:00-05:00\"")]
    [InlineData("recycle health=\"true\" health-fails=0")]
    [InlineData("recycle memory=\"1g\"")]
    [InlineData("recycle \"24h\"")]
    [InlineData("recycle {\n after \"24h\"\n }")]
    [InlineData("recycle")]
    [InlineData("recycle after=\"24h\"\n recycle mem=\"1g\"")]
    [InlineData("recycle mem=\"1g\"\n supervised-by \"outside\"")]
    [InlineData("recycle mem=\"1g\"\n booking #false")]
    public void What_tman_would_refuse_or_never_do_is_a_problem_of_the_entry(string lines)
    {
        var config = AddonConfigFile.Parse($"service \"lane\" {{\n command \"watcher\"\n {lines}\n}}", SupervisedKind.Service);
        Assert.Empty(config.Entries);
        Assert.Contains("lane", config.Held!);
        Assert.Contains("recycle", Assert.Single(config.Problems));
    }

    [Fact]
    public async Task The_rules_go_to_a_tman_that_recycles_and_not_to_another()
    {
        using var s = NewServer();
        Assert.Equal(RecycleView.On, (await s.AddAsync(Lane(Daily), replace: false)).Recycling!.State);
        Assert.Equal(Daily, Assert.Single(_host.Spawns).Booking!.Recycle);
        // What runs has them, whatever tman says it can do now.
        _tman.Recycles = false;
        Assert.Equal(RecycleView.On, (await PassAsync(s)).Recycling!.State);
        var view = await s.RestartAsync("lane");
        Assert.Equal((AddonStates.Running, RecycleView.NeedsTman), (view.State, view.Recycling!.State));
        Assert.Null(_host.Spawns[^1].Booking!.Recycle);
        // A newer tman came: the copy that runs has no rules yet.
        _tman.Recycles = true;
        Assert.Equal(RecycleView.NextStart, (await PassAsync(s)).Recycling!.State);
        Assert.Equal(RecycleView.On, (await s.RestartAsync("lane")).Recycling!.State);
    }

    [Fact]
    public async Task A_program_that_does_not_run_under_tman_says_that_it_is_not_recycled()
    {
        _host.Installed.Add("fleet-run");
        using var s = NewServer();
        var view = await s.AddAsync(Lane(Daily) with { Command = "fleet-run" }, replace: false);
        Assert.Equal((AddonStates.Running, RecycleView.NeedsTman), (view.State, view.Recycling!.State));
    }

    [Fact]
    public async Task One_that_was_started_without_tman_after_all_is_not_said_to_be_recycled()
    {
        _tman.Here = false; // it can, but this start did not come to it
        using var s = NewServer();
        Assert.Equal(RecycleView.NextStart, (await s.AddAsync(Lane(Daily), replace: false)).Recycling!.State);
        Assert.Equal(RecycleView.NextStart, (await PassAsync(s)).Recycling!.State);
    }

    [Theory]
    [InlineData(0, "stopped", false)]
    [InlineData(1, "crash-looping", true)]
    public async Task The_notice_of_a_leak_goes_with_the_run(int code, string end, bool loop)
    {
        using var s = NewServer();
        await s.AddAsync(Lane(Daily), replace: false);
        Recycle("memory", 3, new ServiceLeak(_time.GetUtcNow(), "memory", 40));
        await PassAsync(s);
        // Started again while it runs, the run and its leak are the same: nothing is said anew.
        await s.SetEnabledAsync("lane", true);
        Assert.NotNull(Assert.Single(_host.Leaks).Title);

        _tman.End("r1", code, end, loop: loop);
        _tman.Set("r1", r => r with { Supervised = r.Supervised! with { Leak = new ServiceLeak(_time.GetUtcNow(), "memory", 40) } });
        var view = await PassAsync(s);
        for (var i = 0; view.State != (loop ? AddonStates.CrashLoop : AddonStates.Ended) && i < 200; i++) { await Task.Delay(10); view = await PassAsync(s); }
        Assert.Equal(loop ? AddonStates.CrashLoop : AddonStates.Ended, view.State);
        Assert.Equal((2, null), (_host.Leaks.Count, _host.Leaks[^1].Title));
        Assert.Null(view.Recycling!.Run?.Leak);
    }

    [Fact]
    public async Task A_recycling_is_no_crash_and_is_shown()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(Daily), replace: false);
        _time.Advance(TimeSpan.FromHours(1));
        Recycle("memory", 1);
        var copy = _time.GetUtcNow();
        var view = await PassAsync(s);
        Assert.Equal((AddonStates.Running, false, null, null), (view.State, view.Restarted, view.LastError, view.LastOutput));
        Assert.Equal(copy, view.StartedAt);
        Assert.Equal((1, "memory"), (view.Recycling!.Run!.Recycles, view.Recycling.Run.LastRecycle!.Reason));
        Assert.Empty(_host.Notices.Where(n => n.Title is not null));
        Assert.Empty(_host.Leaks);

        // A crash after it is one.
        _tman.Set("r1", r => r with { Supervised = r.Supervised! with { LastExitAt = _time.GetUtcNow(), LastExitCode = 3, Crashes = 1 } });
        view = await PassAsync(s);
        Assert.Equal((true, "exited with code 3"), (view.Restarted, view.LastError));
    }

    [Fact]
    public async Task A_recycling_that_counted_as_a_crash_shows_its_wait()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(Daily), replace: false);
        _tman.Set("r1", r => r with { Supervised = r.Supervised! with { State = "recycling" } });
        Assert.Equal(AddonStates.Running, (await PassAsync(s)).State);
        var at = _time.GetUtcNow() + TimeSpan.FromMinutes(2);
        _tman.Set("r1", r => r with { Supervised = r.Supervised! with { RestartAt = at } });
        var view = await PassAsync(s);
        Assert.Equal((AddonStates.Backoff, (DateTimeOffset?)at), (view.State, view.RetryAt));
    }

    [Fact]
    public async Task A_leak_is_said_once_also_to_the_next_server_and_taken_back()
    {
        var first = NewServer();
        await first.AddAsync(Lane(Daily), replace: false);
        var leak = new ServiceLeak(_time.GetUtcNow(), "memory", 40);
        Recycle("memory", 3, leak);
        await PassAsync(first);
        await PassAsync(first);
        first.Dispose();
        using var next = NewServer();
        await PassAsync(next);
        Recycle("memory", 4, leak);
        await PassAsync(next);
        var said = Assert.Single(_host.Leaks);
        Assert.Equal("Service lane seems to leak memory", said.Title);
        Assert.Contains("40 MB an hour", said.Body);
        Assert.Contains("held 900 MB", said.Body);

        // tman does not say so any more; then it does again, which is another one.
        Recycle("age", 5);
        await PassAsync(next);
        Assert.Null(_host.Leaks[^1].Title);
        Recycle("memory", 8, new ServiceLeak(_time.GetUtcNow(), "memory", null));
        await PassAsync(next);
        Assert.Equal(3, _host.Leaks.Count);
        await next.SetEnabledAsync("lane", false);
        Assert.Equal((4, null), (_host.Leaks.Count, _host.Leaks[^1].Title));
    }

    [Fact]
    public async Task A_loop_that_was_not_counted_in_crashes_does_not_claim_a_number_of_them()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(new RecycleRules(Health: "curl -fs localhost/up")), replace: false);
        _tman.End("r1", null, "crash-looping", loop: true);
        _tman.Set("r1", r => r with { Supervised = r.Supervised! with { Crashes = 1, LastExitReason = "its health command failed 3 times in a row" } });
        var view = await PassAsync(s);
        for (var i = 0; view.State != AddonStates.CrashLoop && i < 200; i++) { await Task.Delay(10); view = await PassAsync(s); } // its end is seen on another thread
        Assert.Equal((AddonStates.CrashLoop, "ended: its health command failed 3 times in a row"), (view.State, view.LastError));
        var notice = Assert.Single(_host.Notices, n => n.Title is not null);
        Assert.Contains("health command did not pass", notice.Body);
        Assert.DoesNotContain("minutes", notice.Body);
    }

    [Fact]
    public void Tmans_record_of_a_recycling_is_read()
    {
        var run = Assert.Single(FleetServiceRuns.Parse("""
            {"features":["restart","stop-grace","recycle"],"runs":[{"id":"r1","name":"n","state":"running","startedAt":"2026-12-27T10:00:00Z","restartedAt":"2026-12-27T11:00:01Z",
             "supervised":{"state":"running","restartAt":null,"crashes":0,"lastExit":{"at":"2026-12-27T11:00:00Z","exitCode":143,"reason":"its memory is over","output":null},
             "recycles":3,"lastRecycle":{"at":"2026-12-27T11:00:00Z","reason":"memory","memBeforeMb":900,"memAfterMb":null},"leak":{"at":"2026-12-27T11:00:00Z","reason":"x`y","mbPerHour":12.5}}}]}
            """, out var restarts)!);
        Assert.True(restarts);
        var s = run.Supervised!;
        Assert.True(s.WasRecycled);
        Assert.Equal(new DateTimeOffset(2026, 12, 27, 11, 0, 1, TimeSpan.Zero), run.CopyStartedAt);
        Assert.Equal((3, "memory", (long?)900, (long?)null), (s.Recycles, s.LastRecycle!.Reason, s.LastRecycle.MemBeforeMb, s.LastRecycle.MemAfterMb));
        Assert.Equal(("unknown", (double?)12.5), (s.Leak!.Reason, s.Leak.MbPerHour)); // only tman's own words
    }
}
