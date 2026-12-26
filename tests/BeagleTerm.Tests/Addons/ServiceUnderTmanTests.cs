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

    /// <summary>A pass once the end of the service's terminal was seen.</summary>
    private static async Task<AddonView> SeenAsync(AddonSupervisor s)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (s.PendingExitsForTests == 0)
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nothing_is_started_while_tman_does_not_say_what_runs(bool mute)
    {
        if (mute) _tman.Silent = true; else _tman.Mode = RunnerMode.Unknown;
        using var s = NewServer();
        Assert.Equal(AddonStates.Waiting, (await s.AddAsync(Lane(), replace: false)).State);
        Assert.Equal(AddonStates.Waiting, (await PassAsync(s, TimeSpan.FromMinutes(1))).State);
        Assert.Empty(_host.Spawns);
        (_tman.Silent, _tman.Mode) = (false, RunnerMode.Ready);
        Assert.Equal(AddonStates.Running, (await PassAsync(s, TimeSpan.FromMinutes(1))).State);
        Assert.Single(_host.Spawns);
    }

    [Fact]
    public async Task A_host_whose_tman_does_not_restart_leaves_it_to_the_supervisor()
    {
        _tman.Mode = RunnerMode.None;
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        Assert.Null(Assert.Single(_host.Spawns).Booking!.Restart);
        _host.Exit((await ViewAsync(s)).ProcessId!, 1, "x");
        Assert.Equal(AddonStates.Backoff, (await SeenAsync(s)).State);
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
            Assert.Equal(AddonStates.Disabled, (await PassAsync(next)).State);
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
}
