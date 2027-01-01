using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Addons;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Addons;

/// <summary>
/// Services on a host whose tman restarts them, against a fake tman: the cases of
/// tests/Statewalk/models/checked/service-under-tman.kdl. What runs is tman's word, and a start is made only on it.
/// </summary>
public sealed class ServiceUnderTmanTests : IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("bt-service-tman");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeAddonHost _host;
    private readonly FakeServiceRunner _tman;

    public ServiceUnderTmanTests()
    {
        _host = new FakeAddonHost(_time);
        _host.Tman = _tman = new FakeServiceRunner(_host, _time);
    }

    public void Dispose() => _dir.Dispose();

    /// <summary>A second one is the next server, over the same files and the same tman.</summary>
    private AddonSupervisor NewServer() => new(_host, Path.Combine(_dir.Path, "services.kdl"),
        new AddonStateFile(Path.Combine(_dir.Path, "services-state.json")), _time, SupervisedKind.Service);

    private static AddonEntry Lane(string restart = RestartRules.Always) => new("lane", "watcher", ["--on"], Restart: restart);

    private static async Task<AddonView> ViewAsync(AddonSupervisor s) => Assert.Single((await s.ListAsync()).Addons);

    private async Task<AddonView> PassAsync(AddonSupervisor s, TimeSpan? after = null)
    {
        _time.Advance(after ?? AddonSupervisor.RunsEvery);
        await s.ReconcileAsync();
        return await ViewAsync(s);
    }

    /// <summary>A pass once the end of the service's own terminal was seen: that of a copy it replaced may still be pending.</summary>
    private static async Task<AddonView> SeenAsync(AddonSupervisor s)
    {
        var ended = (await ViewAsync(s)).ProcessId;
        Assert.NotNull(ended);
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!s.IsExitPendingForTests(ended))
        {
            Assert.True(DateTime.UtcNow < deadline, "the exit was not seen");
            await Task.Delay(10);
        }
        await s.ReconcileAsync();
        return await ViewAsync(s);
    }

    private int Raised => _host.Notices.Count(n => n.Title is not null);

    /// <summary>The server goes away and its terminals with it; tman's runs stay.</summary>
    private void TerminalsGone()
    {
        foreach (var (pid, _) in _host.AllTagged()) _host.Exit(pid, null, null);
    }

    [Fact]
    public async Task The_rule_goes_to_tman_whose_restarts_are_shown_and_not_repeated()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(RestartRules.OnFailure), replace: false);
        Assert.Equal(RestartRules.OnFailure, Assert.Single(_host.Spawns).Booking!.Restart);
        var at = _time.GetUtcNow() + TimeSpan.FromMinutes(1);
        _tman.Set("r1", r => r with { Supervised = new SupervisedRun("waiting-to-restart", at, 2, _time.GetUtcNow(), 3, "boom") });
        var view = await PassAsync(s);
        Assert.Equal((AddonStates.Backoff, (DateTimeOffset?)at, 2, "exited with code 3", "boom"), (view.State, view.RetryAt, view.RecentCrashes, view.LastError, view.LastOutput));
        Assert.Equal(AddonStates.Backoff, (await PassAsync(s, TimeSpan.FromMinutes(3))).State);
        _tman.Set("r1", r => r with { Supervised = r.Supervised! with { State = "running" } });
        Assert.Equal(AddonStates.Running, (await PassAsync(s)).State);
        Assert.Single(_host.Spawns);
        Assert.Equal(0, Raised);
    }

    [Fact]
    public async Task A_run_that_outlived_its_server_is_the_service_and_no_second_one_is_started()
    {
        using (var s = NewServer()) await s.AddAsync(Lane(), replace: false);
        TerminalsGone();
        using var next = NewServer();
        await next.ReconcileAsync();
        var view = await PassAsync(next);
        Assert.Equal((AddonStates.Running, null), (view.State, view.ProcessId));
        Assert.Single(_host.Spawns);
    }

    [Fact]
    public async Task Nothing_is_started_while_tman_does_not_say_what_runs()
    {
        _tman.Silent = true;
        using var s = NewServer();
        Assert.Equal(AddonStates.Waiting, (await s.AddAsync(Lane(), replace: false)).State);
        Assert.Equal(AddonStates.Waiting, (await PassAsync(s, TimeSpan.FromMinutes(1))).State);
        Assert.Empty(_host.Spawns);
        _tman.Silent = false;
        var view = await PassAsync(s, TimeSpan.FromMinutes(1));
        Assert.Equal((AddonStates.Running, null), (view.State, view.LastError));
        Assert.Single(_host.Spawns);
    }

    [Fact]
    public async Task A_host_whose_tman_does_not_restart_leaves_it_to_the_supervisor()
    {
        _tman.Restarts = false;
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        Assert.Null(Assert.Single(_host.Spawns).Booking!.Restart);
        _host.Exit((await ViewAsync(s)).ProcessId!, 1, "x");
        Assert.Equal(AddonStates.Backoff, (await SeenAsync(s)).State);
        Assert.Equal(0, _tman.Listed); // no wait for tman, and no question to it
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tmans_crash_loop_is_final_and_said_once_also_when_no_server_saw_it(bool seen)
    {
        var first = NewServer();
        await first.AddAsync(Lane(), replace: false);
        if (!seen) first.Dispose();
        _tman.End("r1", 1, "crash-looping", loop: true, output: "boom");
        if (seen) { Assert.Equal(AddonStates.CrashLoop, (await SeenAsync(first)).State); first.Dispose(); }
        using var next = NewServer();
        await next.ReconcileAsync();
        var view = await PassAsync(next, TimeSpan.FromHours(1));
        Assert.Equal((AddonStates.CrashLoop, "boom"), (view.State, view.LastOutput));
        Assert.Single(_host.Spawns);
        Assert.Equal("Service lane keeps crashing", Assert.Single(_host.Notices, n => n.Title is not null).Title);

        // The user's start is a new run, and the old one's end says nothing about it.
        Assert.Equal(AddonStates.Running, (await next.RestartAsync("lane")).State);
        Assert.Equal(AddonStates.Running, (await PassAsync(next)).State);
        Assert.Equal(2, _host.Spawns.Count);
    }

    [Fact]
    public async Task A_stop_reaches_a_run_without_a_terminal_and_is_said_only_when_tman_names_none()
    {
        using (var s = NewServer()) await s.AddAsync(Lane(RestartRules.Never), replace: false);
        TerminalsGone();
        using (var next = NewServer())
        {
            await next.ReconcileAsync();
            _tman.SlowStop = true;
            Assert.Equal(AddonStates.Stopping, (await next.SetEnabledAsync("lane", false)).State);
            Assert.Contains("r1", _tman.Asked);
            _tman.Silent = true;
            Assert.Equal(AddonStates.Stopping, (await PassAsync(next)).State);
            _tman.Silent = false;
            _tman.End("r1", null, "stopped", cut: true);
            Assert.Equal(AddonStates.Disabled, (await PassAsync(next, AddonSupervisor.QuietFor)).State);
        }
        using var third = NewServer();
        await third.ReconcileAsync();
        Assert.Equal(AddonStates.Disabled, (await PassAsync(third)).State);
        Assert.Single(_host.Spawns);
        Assert.Equal(0, Raised);
    }

    [Fact]
    public async Task A_restart_waits_for_the_old_run_to_go()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        _tman.SlowStop = true;
        Assert.Equal(AddonStates.Stopping, (await s.RestartAsync("lane")).State);
        Assert.Single(_host.Spawns);
        _tman.End("r1", null, "stopped", cut: true);
        Assert.Equal(AddonStates.Running, (await PassAsync(s)).State);
        Assert.Equal(2, _host.Spawns.Count);
        _tman.Silent = true;
        Assert.Equal("no-answer", (await Assert.ThrowsAsync<AddonRefusal>(() => s.RestartAsync("lane"))).Reason);
    }

    [Fact]
    public async Task A_removed_service_has_its_run_stopped_also_when_no_server_saw_the_removal()
    {
        using (var s = NewServer()) await s.AddAsync(Lane(), replace: false);
        TerminalsGone();
        File.WriteAllText(Path.Combine(_dir.Path, "services.kdl"), "");
        _tman.Runs.Add(_tman.Runs[0] with { Id = "stranger", Name = "somebody-elses" });
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(["r1"], _tman.Asked);
        Assert.Empty((await next.ListAsync()).Addons);
    }

    [Theory]
    [InlineData(RestartRules.OnFailure, 0, 0)]
    [InlineData(RestartRules.Never, 4, 1)]
    public async Task A_run_that_ended_by_its_rule_stays_ended(string rule, int code, int notices)
    {
        using var s = NewServer();
        await s.AddAsync(Lane(rule), replace: false);
        _tman.End("r1", code);
        var view = await SeenAsync(s);
        Assert.Equal((AddonStates.Ended, $"exited with code {code}"), (view.State, view.LastError));
        Assert.Equal(AddonStates.Ended, (await PassAsync(s, TimeSpan.FromHours(1))).State);
        Assert.Single(_host.Spawns);
        Assert.Equal(notices, Raised);
    }

    [Fact]
    public async Task A_run_that_went_down_with_the_computer_comes_back_at_once_and_one_killed_here_after_the_wait()
    {
        using (var s = NewServer()) await s.AddAsync(Lane(), replace: false);
        _tman.End("r1", null, cut: true);
        using var next = NewServer();
        await next.ReconcileAsync();
        var view = await ViewAsync(next);
        Assert.Equal((AddonStates.Running, null), (view.State, view.LastError));
        _tman.End("r2", null, cut: true);
        Assert.Equal(AddonStates.Backoff, (await SeenAsync(next)).State);
        Assert.Equal(AddonStates.Running, (await PassAsync(next, AddonRules.Backoff(1))).State);
        Assert.Equal(3, _host.Spawns.Count);
        Assert.Equal(0, Raised);
    }

    [Fact]
    public async Task A_program_with_one_run_is_not_run_again_after_the_computer_went_down()
    {
        using (var s = NewServer()) await s.AddAsync(Lane(RestartRules.Never), replace: false);
        _tman.End("r1", null, cut: true);
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Ended, (await ViewAsync(next)).State);
        Assert.Single(_host.Spawns);
        Assert.Equal(1, Raised);
    }

    [Fact]
    public async Task Of_two_live_runs_the_older_stays()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        _time.Advance(TimeSpan.FromSeconds(1));
        _tman.Started("lane");
        Assert.Equal(AddonStates.Running, (await PassAsync(s)).State);
        Assert.Equal(["r2"], _tman.Asked);
        Assert.Single(_host.Spawns);
    }

    /// <summary>The next server hears nothing of what tman can do, or tman lost it: that a run may live is known all the same.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_run_that_may_live_is_looked_for_whatever_tman_can_do_now(bool silent)
    {
        using (var s = NewServer()) await s.AddAsync(Lane(), replace: false);
        TerminalsGone();
        (_tman.Restarts, _tman.Silent) = (false, silent);
        using var next = NewServer();
        await next.ReconcileAsync();
        for (var i = 0; i < 5; i++) await PassAsync(next, TimeSpan.FromMinutes(1));
        Assert.Equal(silent ? AddonStates.Waiting : AddonStates.Running, (await ViewAsync(next)).State);
        Assert.Single(_host.Spawns);
        if (silent)
        {
            Assert.Equal(AddonStates.Stopping, (await next.SetEnabledAsync("lane", false)).State); // not said before it is known
            _tman.Silent = false;
        }
        else await next.SetEnabledAsync("lane", false);
        Assert.Equal(AddonStates.Disabled, (await PassAsync(next, TimeSpan.FromMinutes(1))).State);
        Assert.Equal(["r1"], _tman.Asked);

        // None lives now: this tman does not restart, so the supervisor does.
        Assert.Equal(AddonStates.Running, (await next.SetEnabledAsync("lane", true)).State);
        Assert.Null(_host.Spawns[^1].Booking!.Restart);
        _host.Exit((await ViewAsync(next)).ProcessId!, 1, "x");
        Assert.Equal(AddonStates.Backoff, (await SeenAsync(next)).State);
    }

    [Fact]
    public async Task An_end_nobody_can_explain_yet_is_decided_when_tman_answers_or_restarts_no_more()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        _tman.Silent = true;
        _tman.End("r1", 3, "crash-looping", loop: true);
        Assert.Equal(AddonStates.Waiting, (await SeenAsync(s)).State); // it does not go on as running
        _tman.Restarts = false;
        Assert.Equal(AddonStates.Waiting, (await PassAsync(s, TimeSpan.FromMinutes(2))).State);
        _tman.Silent = false;
        Assert.Equal(AddonStates.CrashLoop, (await PassAsync(s, TimeSpan.FromMinutes(2))).State);
        Assert.Single(_host.Spawns);
    }

    [Fact]
    public async Task A_stop_that_was_not_done_is_asked_again()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        TerminalsGone();
        _tman.FailsToStop = true;
        Assert.Equal(AddonStates.Stopping, (await s.RestartAsync("lane")).State);
        Assert.Equal(AddonStates.Stopping, (await PassAsync(s, TimeSpan.FromSeconds(5))).State);
        Assert.Equal(["r1"], _tman.Asked);
        _tman.FailsToStop = false;
        await PassAsync(s, AddonRules.StopRetry);
        Assert.Equal(["r1", "r1"], _tman.Asked);
        Assert.Equal(AddonStates.Running, (await PassAsync(s)).State);
        Assert.Equal(2, _host.Spawns.Count);
    }

    [Fact]
    public async Task Turned_off_and_on_again_by_hand_it_runs_again_also_when_a_server_went_away_between()
    {
        var file = Path.Combine(_dir.Path, "services.kdl");
        using (var s = NewServer())
        {
            await s.AddAsync(Lane(), replace: false);
            var on = File.ReadAllText(file);
            await s.SetEnabledAsync("lane", false);
            File.WriteAllText(file, on);
            Assert.Equal(AddonStates.Running, (await PassAsync(s)).State);
            // The next server finds the run that this one asked to stop, and starts the service all the same.
            _tman.SlowStop = true;
            await s.RestartAsync("lane");
        }
        TerminalsGone();
        _tman.End("r2", null, "stopped", cut: true);
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Running, (await PassAsync(next)).State);
        Assert.Equal(3, _host.Spawns.Count);
        Assert.Equal(0, Raised);
    }

    [Fact]
    public async Task A_tman_that_hangs_is_asked_once_for_all_and_then_left_alone_for_a_while()
    {
        _tman.Silent = true;
        using var s = NewServer();
        foreach (var name in new[] { "a", "b", "c" }) await s.AddAsync(Lane() with { Name = name }, replace: false);
        _time.Advance(TimeSpan.FromHours(1));
        _tman.Listed = 0;
        await s.ReconcileAsync();
        _time.Advance(TimeSpan.FromSeconds(31));
        await s.ReconcileAsync();
        Assert.Equal(1, _tman.Listed);
    }

    [Theory]
    [InlineData(RestartRules.OnFailure, 0, AddonStates.Ended)]
    [InlineData(RestartRules.OnFailure, 4, AddonStates.Backoff)]
    [InlineData(RestartRules.Never, 0, AddonStates.Ended)]
    public async Task A_run_that_tman_does_not_restart_ends_by_the_rule_and_its_exit_code(string rule, int code, string state)
    {
        using var s = NewServer();
        await s.AddAsync(Lane(rule), replace: false);
        _tman.Set("r1", r => r with { Supervised = null });
        _tman.End("r1", code);
        _tman.Set("r1", r => r with { Supervised = null });
        var view = await SeenAsync(s);
        Assert.Equal((state, $"exited with code {code}"), (view.State, view.LastError));
        Assert.Equal(0, Raised);
    }

    [Fact]
    public async Task An_entry_changed_while_the_old_one_keeps_crashing_is_what_starts_next()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        _tman.Set("r1", r => r with { Supervised = new SupervisedRun("waiting-to-restart", _time.GetUtcNow() + TimeSpan.FromMinutes(5), 2, _time.GetUtcNow(), 3, "boom") });
        await PassAsync(s);
        await s.AddAsync(Lane() with { Args = ["--fixed"] }, replace: true);
        Assert.Equal(["r1"], _tman.Asked);
        Assert.Equal(AddonStates.Running, (await PassAsync(s)).State);
        Assert.Equal(["--fixed"], _host.Spawns[^1].Args);
        Assert.Equal((2, 0), (_host.Spawns.Count, Raised));

        // One that ran out its crash loop as the old entry stops only that one.
        await s.AddAsync(Lane() with { Args = ["--again"] }, replace: true);
        _tman.End("r2", 1, "crash-looping", loop: true);
        Assert.Equal(AddonStates.Backoff, (await SeenAsync(s)).State);
        Assert.Equal(0, Raised);
    }

    /// <summary>The end of the replaced copy is heard of late, and that of the copy after it later still.</summary>
    [Fact]
    public async Task The_late_exit_of_a_replaced_copy_is_not_taken_for_that_of_the_one_that_ended()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        var replaced = (await ViewAsync(s)).ProcessId!;
        _host.HoldExit(replaced);
        _tman.Set("r1", r => r with { Supervised = new SupervisedRun("waiting-to-restart", _time.GetUtcNow() + TimeSpan.FromMinutes(5), 2, _time.GetUtcNow(), 3, "boom") });
        await PassAsync(s);
        await s.AddAsync(Lane() with { Args = ["--fixed"] }, replace: true);
        var current = (await PassAsync(s)).ProcessId!;
        Assert.NotEqual(replaced, current);
        _host.HoldExit(current);
        await s.AddAsync(Lane() with { Args = ["--again"] }, replace: true);

        _host.ReleaseExit(replaced);
        await EventWaiters.WaitForConditionAsync(() => s.IsExitPendingForTests(replaced), TestTimeouts.Hang, "the exit of the replaced copy");
        _tman.End("r2", 1, "crash-looping", loop: true);
        var seen = SeenAsync(s);
        _host.ReleaseExit(current);
        Assert.Equal(AddonStates.Backoff, (await seen).State);
    }

    [Fact]
    public async Task Each_end_is_decided_on_once()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        _tman.End("r1", null, cut: true);
        Assert.Equal(AddonStates.Backoff, (await SeenAsync(s)).State);
        await PassAsync(s, AddonRules.Backoff(1));
        _tman.End("r2", null, cut: true);
        Assert.Equal(AddonStates.Backoff, (await SeenAsync(s)).State);
        Assert.Equal(AddonStates.Backoff, (await PassAsync(s, TimeSpan.FromSeconds(1))).State);
        Assert.Equal(2, _host.Spawns.Count);
    }

    [Fact]
    public async Task A_half_saved_file_ends_no_run_that_outlived_its_server()
    {
        using (var s = NewServer()) await s.AddAsync(Lane(RestartRules.Never), replace: false);
        TerminalsGone();
        using var next = NewServer();
        await next.ReconcileAsync();
        var file = Path.Combine(_dir.Path, "services.kdl");
        var whole = File.ReadAllText(file);
        File.WriteAllText(file, "");
        await next.ReconcileAsync();
        File.WriteAllText(file, whole);
        Assert.Equal(AddonStates.Running, (await PassAsync(next)).State);
        Assert.Empty(_tman.Asked);
        Assert.Single(_host.Spawns);
    }

    [Fact]
    public async Task A_start_waits_for_the_first_poll_of_a_tman_that_restarts()
    {
        using (var s = NewServer()) await s.AddAsync(Lane(), replace: false);
        _tman.End("r1", null, cut: true);
        (_tman.Restarts, _tman.RestartsSoon) = (false, true);
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Waiting, (await ViewAsync(next)).State);
        (_tman.Restarts, _tman.RestartsSoon) = (true, false);
        Assert.Equal(AddonStates.Running, (await PassAsync(next)).State);
        Assert.Equal(RestartRules.Always, _host.Spawns[^1].Booking!.Restart);
    }

    [Fact]
    public async Task With_tman_gone_only_the_users_own_start_goes_past_a_run_that_may_live()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        TerminalsGone();
        (_tman.Silent, _tman.Restarts) = (true, false);
        Assert.Equal(AddonStates.Waiting, (await SeenAsync(s)).State);
        Assert.Equal("no-answer", (await Assert.ThrowsAsync<AddonRefusal>(() => s.RestartAsync("lane"))).Reason);
        _tman.Missing = true;
        Assert.Equal(AddonStates.Waiting, (await PassAsync(s, TimeSpan.FromMinutes(5))).State);
        Assert.Single(_host.Spawns);
        var view = await s.RestartAsync("lane");
        Assert.Equal((AddonStates.Running, null), (view.State, view.LastError));
        Assert.Equal(2, _host.Spawns.Count);
    }

    [Fact]
    public async Task With_its_records_lost_a_live_run_is_still_looked_for()
    {
        using (var s = NewServer()) await s.AddAsync(Lane(), replace: false);
        TerminalsGone();
        File.WriteAllText(Path.Combine(_dir.Path, "services-state.json"), "{");
        _tman.Restarts = false;
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Running, (await PassAsync(next)).State);
        Assert.Single(_host.Spawns);
    }

    [Theory]
    [InlineData("crash-looping", AddonStates.CrashLoop)]
    [InlineData("stopped", AddonStates.Ended)]
    public async Task A_start_of_one_that_already_runs_changes_nothing_of_what_its_end_means(string state, string shown)
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        _time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(AddonStates.Running, (await s.SetEnabledAsync("lane", true)).State);
        _tman.End("r1", 1, state, loop: state == "crash-looping");
        var view = await SeenAsync(s);
        Assert.Equal(shown, view.State);
        if (shown == AddonStates.CrashLoop) Assert.Equal(3, view.RecentCrashes);
        await PassAsync(s, TimeSpan.FromMinutes(10));
        Assert.Single(_host.Spawns);
    }

    [Theory]
    [InlineData("watcher", false)]
    [InlineData("fleet-run", true)]
    public async Task One_that_does_not_go_under_tman_never_asks_it(string command, bool booked)
    {
        _tman.Silent = true;
        _host.Installed.Add(command);
        using var s = NewServer();
        await s.AddAsync(new AddonEntry("lane", command, [], Service: booked, Restart: RestartRules.Always), replace: false);
        _host.Exit((await ViewAsync(s)).ProcessId!, 1, "x");
        Assert.Equal(AddonStates.Backoff, (await SeenAsync(s)).State);
        Assert.Equal(AddonStates.Running, (await s.RestartAsync("lane")).State);
        Assert.Equal(AddonStates.Disabled, (await s.SetEnabledAsync("lane", false)).State);
        Assert.Equal(0, _tman.Listed);
        Assert.All(_host.Spawns, p => Assert.Null(p.Booking?.Restart));
    }

    [Fact]
    public async Task With_tman_gone_a_stop_ends_and_the_next_start_is_the_users_word()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        (_tman.Silent, _tman.Restarts, _tman.Missing, _tman.Here) = (true, false, true, false);
        _time.Advance(TimeSpan.FromMinutes(2));
        var off = await s.SetEnabledAsync("lane", false);
        Assert.Equal(AddonStates.Disabled, off.State);
        Assert.Contains("no tman any more", off.LastError);
        Assert.Equal(AddonStates.Running, (await s.SetEnabledAsync("lane", true)).State);
        Assert.Equal(2, _host.Spawns.Count);
    }

    [Fact]
    public async Task An_old_run_that_shows_up_beside_one_started_without_tman_is_stopped()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        TerminalsGone();
        (_tman.Silent, _tman.Restarts, _tman.Missing, _tman.Here) = (true, false, true, false);
        await SeenAsync(s);
        var direct = (await s.RestartAsync("lane")).ProcessId;
        (_tman.Silent, _tman.Restarts, _tman.Missing, _tman.Here) = (false, true, false, true);
        var view = await PassAsync(s, TimeSpan.FromMinutes(2));
        Assert.Equal((AddonStates.Running, direct), (view.State, view.ProcessId));
        Assert.Equal(["r1"], _tman.Asked);
        view = await PassAsync(s);
        Assert.Equal((AddonStates.Running, direct), (view.State, view.ProcessId));
        Assert.Equal(2, _host.Spawns.Count);
    }

    /// <summary>A tman that is updated to one that restarts finds the service in the run it already has: that is no second copy.</summary>
    [Fact]
    public async Task A_run_made_before_tman_could_restart_is_the_service_afterwards()
    {
        _tman.Restarts = false;
        using var s = NewServer();
        var pid = (await s.AddAsync(Lane(), replace: false)).ProcessId;
        _tman.Started("lane", pid);
        _tman.Restarts = true;
        Assert.Equal((AddonStates.Running, pid), ((await PassAsync(s)).State, (await ViewAsync(s)).ProcessId));
        Assert.Empty(_tman.Asked);
    }

    [Fact]
    public async Task Removed_and_added_again_it_waits_for_the_old_run_also_under_the_next_server()
    {
        using (var s = NewServer())
        {
            await s.AddAsync(Lane(), replace: false);
            TerminalsGone();
            _tman.FailsToStop = true;
            await s.RemoveAsync("lane");
            Assert.Equal(AddonStates.Stopping, (await s.AddAsync(Lane(), replace: false)).State);
        }
        _tman.Silent = true;
        _tman.Restarts = false;
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Waiting, (await ViewAsync(next)).State);
        Assert.Single(_host.Spawns);
    }

    [Fact]
    public async Task Lost_records_hold_nothing_up_on_a_host_that_has_no_tman()
    {
        _tman.Restarts = false;
        using (var s = NewServer()) await s.AddAsync(Lane(), replace: false);
        TerminalsGone();
        File.WriteAllText(Path.Combine(_dir.Path, "services-state.json"), "{");
        _tman.Silent = true;
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Waiting, (await ViewAsync(next)).State);
        (_tman.Missing, _tman.Here) = (true, false); // its first look has found none
        var view = await PassAsync(next);
        Assert.Equal((AddonStates.Running, null), (view.State, view.LastError));
    }

    /// <summary>The server goes away while the run it asked to stop has its grace: the next one carries the restart through.</summary>
    [Theory]
    [InlineData("stopping")]
    [InlineData("running")]
    public async Task A_restart_is_finished_by_the_next_server(string shown)
    {
        _tman.SlowStop = true;
        using (var s = NewServer())
        {
            await s.AddAsync(Lane(), replace: false);
            Assert.Equal(AddonStates.Stopping, (await s.RestartAsync("lane")).State);
        }
        TerminalsGone();
        _tman.Set("r1", r => r with { Supervised = r.Supervised! with { State = shown } });
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Stopping, (await PassAsync(next)).State);
        _tman.End("r1", null, "stopped", cut: true);
        Assert.Equal(AddonStates.Running, (await PassAsync(next)).State);
        Assert.Equal(2, _host.Spawns.Count);
        Assert.Equal(0, Raised);
    }

    [Fact]
    public async Task A_start_asks_again_before_it_believes_that_tman_is_gone()
    {
        using (var s = NewServer()) await s.AddAsync(Lane(), replace: false);
        TerminalsGone();
        (_tman.Restarts, _tman.Missing) = (false, true); // what its last poll said; it is back, and answers
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Running, (await next.SetEnabledAsync("lane", true)).State);
        Assert.Single(_host.Spawns);
    }

    [Fact]
    public async Task What_the_last_copy_said_goes_when_tman_starts_the_next_in_the_same_terminal()
    {
        using var s = NewServer();
        var id = (await s.AddAsync(Lane(), replace: false)).ProcessId!;
        ProgramStatusRecord Says(string msg) => new(null, "error", null, null, null, null, msg, _time.GetUtcNow().UtcDateTime, ProgramStatusProtocol.SourceOsc7501);
        _host.Words[id] = Says("the token was refused");
        await PassAsync(s);
        Assert.Equal(1, Raised);
        _time.Advance(TimeSpan.FromMinutes(1));
        var ended = _time.GetUtcNow();
        _tman.Set("r1", r => r with { Supervised = new SupervisedRun("running", null, 1, ended, 1, null) });
        var next = await PassAsync(s);
        Assert.Null(next.Says);
        Assert.True(next.Restarted);
        Assert.Equal(ended, next.StartedAt);
        _host.Words[id] = Says("no disk"); // the new copy's own
        Assert.Equal("no disk", (await PassAsync(s)).Says!.Msg);
    }
}
