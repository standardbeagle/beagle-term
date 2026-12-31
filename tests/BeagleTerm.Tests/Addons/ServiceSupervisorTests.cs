using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Addons;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static BeagleTerm.Tests.Addons.RpcWire;

namespace BeagleTerm.Tests.Addons;

/// <summary>
/// Services (docs/features/services.md) on the add-ons' supervisor, a fake host and a fake clock: what a restart rule changes,
/// a user's stop that outlives the server, and a service that an outside supervisor runs. The cases are those of
/// tests/Statewalk/models/checked/addon-lifecycle.kdl; what services share with add-ons is <see cref="AddonSupervisorTests"/>'.
/// </summary>
public sealed class ServiceSupervisorTests : IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("bt-service");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeAddonHost _host;

    public ServiceSupervisorTests() => _host = new FakeAddonHost(_time);

    public void Dispose() => _dir.Dispose();

    private string ConfigPath => Path.Combine(_dir.Path, "services.kdl");

    /// <summary>A supervisor of a server that starts now: a second one is the next server, over the same files.</summary>
    private AddonSupervisor NewServer() =>
        new(_host, ConfigPath, new AddonStateFile(Path.Combine(_dir.Path, "services-state.json")), _time, SupervisedKind.Service);

    private static AddonEntry Lane(string restart = RestartRules.Always) => new("lane", "watcher", ["--on"], Restart: restart);

    private static async Task<AddonView> ViewAsync(AddonSupervisor s) => Assert.Single((await s.ListAsync()).Addons);

    private async Task<AddonView> EndsAsync(AddonSupervisor s, int? code)
    {
        _host.Exit((await ViewAsync(s)).ProcessId!, code, "last words");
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

    [Fact]
    public async Task A_killed_service_comes_back_once()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        Assert.Equal(AddonStates.Backoff, (await EndsAsync(s, null)).State);
        _time.Advance(AddonRules.Backoff(1));
        await s.ReconcileAsync();
        await s.ReconcileAsync();
        Assert.Equal(AddonStates.Running, (await ViewAsync(s)).State);
        Assert.True((await ViewAsync(s)).Restarted);
        Assert.False((await s.RestartAsync("lane")).Restarted); // the user's own
        Assert.Equal(3, _host.Spawns.Count);
        Assert.Single(_host.AllTagged());
        Assert.Equal("service:lane", _host.Spawns[1].Tag);
        Assert.Equal(0, Raised);
    }

    [Fact]
    public async Task A_command_in_the_services_own_folder_is_found_there()
    {
        var folder = Path.GetFullPath("/srv/app");
        var program = Path.Combine(folder, "feed.sh");
        _host.Installed.Add(program);
        using var s = NewServer();
        await s.AddAsync(new AddonEntry("feed", "./feed.sh", [], Cwd: folder), replace: false);
        Assert.Equal(AddonStates.Running, (await ViewAsync(s)).State);
        Assert.EndsWith(program, Assert.Single(_host.Spawns).Command);
    }

    /// <summary>A pass that has seen the end of every process asked to leave.</summary>
    private static async Task PassAsync(AddonSupervisor s, Func<bool> until)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!until())
        {
            Assert.True(DateTime.UtcNow < deadline, "it did not come to that");
            await Task.Delay(10);
            await s.ReconcileAsync();
        }
    }

    [Fact]
    public async Task A_server_about_to_stop_asks_it_to_leave_and_the_next_one_starts_it()
    {
        using (var s = NewServer())
        {
            await s.AddAsync(Lane(), replace: false);
            await s.LeaveAsync();
            Assert.Equal(AddonSupervisor.LeaveGrace, Assert.Single(_host.AskedToLeave).Grace);
            _time.Advance(TimeSpan.FromMinutes(1));
            await PassAsync(s, () => s.PendingExitsForTests == 0 && _host.AllTagged().Count == 0);
            await s.RestartAsync("lane"); // also when somebody asks for it
            Assert.Single(_host.Spawns);
        }
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Running, (await ViewAsync(next)).State);
        Assert.Equal(2, _host.Spawns.Count);
        Assert.Equal(0, Raised);
    }

    [Fact]
    public async Task A_server_that_goes_on_after_all_starts_it_again_once_the_old_copy_is_gone()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        _host.LeavesLate = true;
        _host.Draining = true; // the plan waits for idle again
        var leaving = s.LeaveAsync();
        await PassAsync(s, () => _host.AskedToLeave.Count == 1);
        s.Stay();
        // Asked again before it has gone: it still has its time, and the ask waits for it.
        var again = s.LeaveAsync();
        s.Stay();
        await s.ReconcileAsync();
        Assert.Single(_host.Spawns);
        _host.Exit(_host.Spawns[0].ProcessId, null, null);
        await leaving.WaitAsync(TestTimeouts.Hang);
        await again.WaitAsync(TestTimeouts.Hang);
        Assert.Single(_host.AskedToLeave);
        await PassAsync(s, () => _host.Spawns.Count == 2);
        var view = await ViewAsync(s);
        Assert.Equal(AddonStates.Running, view.State);
        Assert.Equal(0, view.RecentCrashes);
    }

    [Fact]
    public async Task A_stop_taken_back_before_anyone_was_asked_ends_nothing()
    {
        using var s = NewServer();
        _host.SpawnGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var adding = s.AddAsync(Lane(), replace: false); // holds the supervisor
        var leaving = s.LeaveAsync();
        s.Stay();
        _host.SpawnGate.SetResult();
        await adding.WaitAsync(TestTimeouts.Hang);
        await leaving.WaitAsync(TestTimeouts.Hang);
        await s.ReconcileAsync();
        Assert.Empty(_host.AskedToLeave);
        Assert.Equal(AddonStates.Running, (await ViewAsync(s)).State);
    }

    [Fact]
    public async Task A_stop_with_nobody_to_ask_goes_on_at_once()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(RestartRules.Never), replace: false);
        await s.AddAsync(Lane() with { Name = "off", Enabled = false }, replace: false);
        Assert.True(s.LeaveAsync().IsCompleted);
    }

    [Fact]
    public async Task A_slow_start_costs_the_others_no_time_to_leave()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        _host.SpawnGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var adding = s.AddAsync(Lane() with { Name = "slow" }, replace: false);
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (_host.Folders.Count < 2)
        {
            Assert.True(DateTime.UtcNow < deadline, "the slow one was not started");
            await Task.Delay(10);
        }
        var leaving = s.LeaveAsync();
        while (_host.AskedToLeave.Count == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the running one was not asked");
            await Task.Delay(10);
        }
        _host.SpawnGate.SetResult();
        await adding.WaitAsync(TestTimeouts.Hang);
        await leaving.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(2, _host.AskedToLeave.Count); // and the one that came late
    }

    [Fact]
    public async Task One_run_only_and_one_that_others_restart_are_not_asked_to_leave()
    {
        using var s = NewServer();
        var once = (await s.AddAsync(Lane(RestartRules.Never), replace: false)).ProcessId!;
        await s.AddAsync(Lane() with { Name = "theirs", Outside = true }, replace: false);
        var theirs = _host.Live(SupervisedKind.OutsideTag("theirs"));
        var ours = (await s.AddAsync(Lane() with { Name = "ours" }, replace: false)).ProcessId!;
        await s.LeaveAsync();
        Assert.Equal(ours, Assert.Single(_host.AskedToLeave).ProcessId);
        Assert.Equal((false, false), (s.ComesBack(once), s.ComesBack(theirs)));
    }

    [Fact]
    public async Task A_changed_one_is_not_continued_as_what_it_was()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        _host.Resumes[_host.Spawns[0].ProcessId] = Resume("watcher", "--resume", "42");
        await s.AddAsync(Lane() with { Args = ["--other"] }, replace: true);
        await s.ReconcileAsync();
        if (_host.Spawns.Count == 1) await s.RestartAsync("lane");
        Assert.Equal(["--other"], _host.Spawns[1].Args);
    }

    [Fact]
    public async Task One_whose_start_took_long_is_continued_too()
    {
        using var s = NewServer();
        _host.Slow = "";
        await s.AddAsync(Lane(), replace: false);
        var id = _host.Live("service:lane");
        _host.Resumes[id] = Resume("watcher", "--resume", "42");
        _host.Slow = null;
        _time.Advance(AddonRules.DrainRetry);
        await s.ReconcileAsync(); // taken back
        await s.ReconcileAsync();
        // The clock may move only once the exit is counted: the wait begins there.
        Assert.Equal(AddonStates.Backoff, (await EndsAsync(s, 1)).State);
        _time.Advance(AddonRules.Backoff(1));
        await PassAsync(s, () => _host.Spawns.Count == 1);
        Assert.Equal(["--resume", "42"], _host.Spawns[0].Args);
    }

    [Fact]
    public async Task One_that_reports_the_same_command_and_fails_again_is_started_as_declared()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        _host.Resumes[_host.Spawns[0].ProcessId] = Resume("watcher", "--resume", "42");
        await s.ReconcileAsync();
        await EndsAsync(s, 1);
        _host.Defer = true; // put off: the command is still there for the start that is made
        _time.Advance(AddonRules.Backoff(1));
        await s.ReconcileAsync();
        _host.Defer = false;
        _time.Advance(AddonRules.DrainRetry);
        await s.ReconcileAsync();
        Assert.Equal(["--resume", "42"], _host.Spawns[1].Args);
        _host.Resumes[_host.Spawns[1].ProcessId] = Resume("watcher", "--resume", "42");
        await s.ReconcileAsync();
        await EndsAsync(s, 1);
        _time.Advance(AddonRules.Backoff(2));
        await s.ReconcileAsync();
        Assert.Equal(["--on"], _host.Spawns[2].Args);
    }

    private static ResumeCommand Resume(params string[] argv) => new(argv, "/work/lane");

    [Fact]
    public async Task One_that_failed_is_continued_with_the_command_it_reported_and_only_once()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        _host.Resumes[_host.Spawns[0].ProcessId] = Resume("watcher", "--resume", "42");
        await s.ReconcileAsync();
        await EndsAsync(s, 1);
        _time.Advance(AddonRules.Backoff(1));
        await s.ReconcileAsync();
        Assert.Equal(["--resume", "42"], _host.Spawns[1].Args);
        Assert.Equal("/work/lane", _host.Folders[1]);
        await EndsAsync(s, 1); // it could not be continued, and reported nothing
        _time.Advance(AddonRules.Backoff(2));
        await s.ReconcileAsync();
        Assert.Equal(["--on"], _host.Spawns[2].Args);
    }

    [Fact]
    public async Task The_next_server_continues_it_with_the_command_it_reported()
    {
        using (var s = NewServer())
        {
            await s.AddAsync(Lane(), replace: false);
            _host.Resumes[_host.Spawns[0].ProcessId] = Resume("watcher", "--resume", "42");
            await s.LeaveAsync();
        }
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(["--resume", "42"], _host.Spawns[1].Args);
    }

    [Theory]
    [InlineData("done")]
    [InlineData("stopped")]
    [InlineData("taken back")]
    [InlineData("not here")]
    public async Task It_starts_as_declared_when_there_is_nothing_to_continue(string why)
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        var first = _host.Spawns[0].ProcessId;
        _host.Resumes[first] = Resume(why == "not here" ? "gone" : "watcher", "--resume", "42");
        await s.ReconcileAsync();
        if (why == "stopped")
        {
            await s.SetEnabledAsync("lane", false);
            await s.SetEnabledAsync("lane", true);
        }
        else
        {
            if (why == "taken back") { _host.Resumes.Clear(); await s.ReconcileAsync(); }
            await EndsAsync(s, why == "done" ? 0 : 1);
            _time.Advance(AddonRules.Backoff(1));
        }
        await s.ReconcileAsync();
        Assert.Equal(["--on"], _host.Spawns[1].Args);
    }

    [Fact]
    public async Task Three_quick_crashes_stop_it_with_one_notice_also_for_the_next_server()
    {
        using (var s = NewServer())
        {
            await s.AddAsync(Lane(), replace: false);
            for (var i = 1; i <= 2; i++)
            {
                await EndsAsync(s, 1);
                _time.Advance(AddonRules.Backoff(i));
                await s.ReconcileAsync();
            }
            Assert.Equal(AddonStates.CrashLoop, (await EndsAsync(s, 1)).State);
        }
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.CrashLoop, (await ViewAsync(next)).State);
        Assert.Equal(3, _host.Spawns.Count);
        Assert.Equal("Service lane keeps crashing", Assert.Single(_host.Notices, n => n.Title is not null).Title);
    }

    [Fact]
    public async Task A_users_stop_stays_a_stop_after_a_server_restart()
    {
        using (var s = NewServer())
        {
            await s.AddAsync(Lane(), replace: false);
            Assert.Equal(AddonStates.Disabled, (await s.SetEnabledAsync("lane", false)).State);
        }
        Assert.Empty(_host.AllTagged());
        using var next = NewServer();
        await next.ReconcileAsync();
        _time.Advance(TimeSpan.FromHours(1));
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Disabled, (await ViewAsync(next)).State);
        Assert.Single(_host.Spawns);
        Assert.Equal(AddonStates.Running, (await next.SetEnabledAsync("lane", true)).State);
    }

    [Theory]
    [InlineData(RestartRules.Always)]
    [InlineData(RestartRules.OnFailure)]
    [InlineData(RestartRules.Never)]
    public async Task A_live_upgrade_leaves_exactly_one_copy_and_the_same_one(string rule)
    {
        string? before;
        using (var s = NewServer()) before = (await s.AddAsync(Lane(rule), replace: false)).ProcessId;
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal((AddonStates.Running, before), ((await ViewAsync(next)).State, (await ViewAsync(next)).ProcessId));
        Assert.Single(_host.AllTagged());
        Assert.Empty(_host.Stopped);
    }

    [Fact]
    public async Task On_failure_a_clean_end_is_the_end_and_a_failure_is_not()
    {
        using (var s = NewServer())
        {
            await s.AddAsync(Lane(RestartRules.OnFailure), replace: false);
            Assert.Equal(AddonStates.Backoff, (await EndsAsync(s, 3)).State);
            _time.Advance(AddonRules.Backoff(1));
            await s.ReconcileAsync();
            Assert.Equal(AddonStates.Ended, (await EndsAsync(s, 0)).State);
        }
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Ended, (await ViewAsync(next)).State);
        Assert.Equal(2, _host.Spawns.Count);
        Assert.Equal(0, Raised);
        Assert.Equal(AddonStates.Running, (await next.SetEnabledAsync("lane", true)).State);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(7, 1)]
    public async Task Never_runs_it_once_and_says_so_only_when_it_failed(int code, int notices)
    {
        using var s = NewServer();
        await s.AddAsync(Lane(RestartRules.Never), replace: false);
        Assert.Equal(AddonStates.Ended, (await EndsAsync(s, code)).State);
        _time.Advance(TimeSpan.FromHours(1));
        await s.ReconcileAsync();
        Assert.Single(_host.Spawns);
        Assert.Equal(notices, Raised);
        Assert.Equal(AddonStates.Running, (await s.RestartAsync("lane")).State);
    }

    [Fact]
    public async Task Never_is_not_run_again_when_the_server_and_the_program_went_together()
    {
        using (var s = NewServer()) _ = (await s.AddAsync(Lane(RestartRules.Never), replace: false)).ProcessId;
        _host.Exit(_host.Spawns[0].ProcessId, null, null); // a reboot: nobody saw it end
        using var next = NewServer();
        await next.ReconcileAsync();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Ended, (await ViewAsync(next)).State);
        Assert.Single(_host.Spawns);
        Assert.Equal(1, Raised);
        Assert.Equal(AddonStates.Running, (await next.SetEnabledAsync("lane", true)).State);
    }

    [Fact]
    public async Task Never_that_was_only_put_off_still_has_its_one_run()
    {
        _host.Defer = true;
        using var s = NewServer();
        Assert.Equal(AddonStates.Waiting, (await s.AddAsync(Lane(RestartRules.Never), replace: false)).State);
        _host.Defer = false;
        _time.Advance(AddonRules.DrainRetry);
        await s.ReconcileAsync();
        Assert.Equal(AddonStates.Running, (await ViewAsync(s)).State);
    }

    [Fact]
    public async Task An_end_while_the_server_stops_is_no_end_for_on_failure()
    {
        using (var s = NewServer())
        {
            await s.AddAsync(Lane(RestartRules.OnFailure), replace: false);
            _host.Stopping = true;
            await EndsAsync(s, 0);
        }
        _host.Stopping = false;
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Running, (await ViewAsync(next)).State);
        Assert.Equal(2, _host.Spawns.Count);
    }

    /// <summary>The notice about a changed file is there because a changed entry makes this server run a program.</summary>
    [Fact]
    public async Task A_hand_written_entry_is_said_when_it_runs_here_or_did_and_not_when_only_something_else_starts_it()
    {
        var theirs = Lane() with { Outside = true };
        using (var s = NewServer())
        {
            await HandWritten(s, theirs);
            await HandWritten(s, theirs with { Args = ["--other"] });
            await HandWritten(s); // it ended, and its supervisor took it out
            await HandWritten(s, theirs);
            Assert.Empty(_host.Outside);
        }
        // Also across servers: what it was is kept.
        using (var s = NewServer()) await HandWritten(s, Lane());
        Assert.Equal(["lane"], _host.Outside);
        using (var s = NewServer()) await HandWritten(s, theirs);
        Assert.Equal(["lane", "lane"], _host.Outside);

        async Task HandWritten(AddonSupervisor s, params AddonEntry[] entries)
        {
            await File.WriteAllTextAsync(ConfigPath, AddonConfigFile.Format(entries, kind: SupervisedKind.Service));
            await s.ReconcileAsync();
            await s.ReconcileAsync();
        }
    }

    [Fact]
    public async Task One_an_outside_supervisor_runs_is_shown_and_never_started_or_ended()
    {
        using var s = NewServer();
        Assert.Equal(AddonStates.Ended, (await s.AddAsync(Lane() with { Outside = true }, replace: false)).State);
        var theirs = _host.Live(SupervisedKind.OutsideTag("lane"));
        var view = await ViewAsync(s);
        Assert.Equal((AddonStates.Running, theirs), (view.State, view.ProcessId));
        Assert.Equal("outside", (await Assert.ThrowsAsync<AddonRefusal>(() => s.RestartAsync("lane"))).Reason);
        Assert.Equal("outside", (await Assert.ThrowsAsync<AddonRefusal>(() => s.SetEnabledAsync("lane", false))).Reason);
        _host.Exit(theirs, 1, null);
        await s.ReconcileAsync();
        Assert.Equal(AddonStates.Ended, (await ViewAsync(s)).State);

        _host.Live(SupervisedKind.OutsideTag("lane"));
        await s.RemoveAsync("lane");
        Assert.Empty(_host.Spawns);
        Assert.Empty(_host.Stopped);
        Assert.Equal(0, Raised);
    }

    [Fact]
    public async Task Handing_it_to_an_outside_supervisor_ends_the_copy_of_our_own()
    {
        using var s = NewServer();
        var ours = (await s.AddAsync(Lane(), replace: false)).ProcessId!;
        await s.AddAsync(Lane() with { Outside = true }, replace: true);
        Assert.Equal([ours], _host.Stopped);
        Assert.Equal(AddonStates.Ended, (await ViewAsync(s)).State);
        Assert.Single(_host.Spawns);
    }

    [Fact]
    public async Task Taking_it_over_from_an_outside_supervisor_starts_a_copy_of_our_own()
    {
        using var s = NewServer();
        await s.AddAsync(Lane() with { Outside = true }, replace: false);
        var theirs = _host.Live(SupervisedKind.OutsideTag("lane"));
        Assert.Equal(theirs, (await ViewAsync(s)).ProcessId);
        var view = await s.AddAsync(Lane(), replace: true);
        Assert.Equal((AddonStates.Running, _host.Spawns.Single().ProcessId), (view.State, view.ProcessId));
        Assert.NotEqual(theirs, view.ProcessId);
        Assert.Empty(_host.Stopped);
    }

    [Theory]
    [InlineData(RestartRules.Always)]
    [InlineData(RestartRules.Never)]
    public async Task Changed_to_never_while_it_runs_it_is_not_run_again_after_a_reboot(string before)
    {
        using (var s = NewServer())
        {
            await s.AddAsync(Lane(before), replace: false);
            await s.AddAsync(Lane(RestartRules.Never) with { MemoryMb = 128 }, replace: true);
        }
        _host.Exit(_host.Spawns.Single().ProcessId, null, null);
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Ended, (await ViewAsync(next)).State);
        Assert.Single(_host.Spawns);
    }

    [Fact]
    public async Task Never_with_a_slow_start_that_came_and_went_is_not_started_again()
    {
        _host.Slow = "";
        using var s = NewServer();
        Assert.Equal(AddonStates.Waiting, (await s.AddAsync(Lane(RestartRules.Never), replace: false)).State);
        // It starts after all, and is done before anybody looks.
        _host.Slow = _host.Live("service:lane");
        _host.Exit(_host.Slow, 0, null);
        _time.Advance(AddonRules.DrainRetry);
        await s.ReconcileAsync();
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (s.PendingExitsForTests == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the exit was not seen");
            await Task.Delay(10);
        }
        await s.ReconcileAsync();
        Assert.Equal(AddonStates.Ended, (await ViewAsync(s)).State);
        Assert.Empty(_host.Spawns);
        Assert.Equal(0, Raised);
    }

    [Fact]
    public async Task Never_is_not_started_while_that_it_ran_cannot_be_written_down()
    {
        var state = Path.Combine(_dir.Path, "services-state.json");
        Directory.CreateDirectory(state); // a write to it fails
        using var s = NewServer();
        Assert.Equal(AddonStates.Waiting, (await s.AddAsync(Lane(RestartRules.Never), replace: false)).State);
        Assert.Empty(_host.Spawns);
        Directory.Delete(state);
        _time.Advance(AddonRules.DrainRetry);
        await s.ReconcileAsync();
        Assert.Equal(AddonStates.Running, (await ViewAsync(s)).State);
    }

    [Fact]
    public async Task Never_is_not_started_by_a_server_that_cannot_read_what_ran()
    {
        using (var s = NewServer()) await s.AddAsync(Lane(RestartRules.Never), replace: false);
        _host.Exit(_host.Spawns.Single().ProcessId, null, null);
        await File.WriteAllTextAsync(Path.Combine(_dir.Path, "services-state.json"), "{ torn");
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Ended, (await ViewAsync(next)).State);
        Assert.Single(_host.Spawns);
        // One declared from now on is new, whatever became of the old records.
        Assert.Equal(AddonStates.Running, (await next.AddAsync(Lane(RestartRules.Never) with { Name = "other" }, replace: false)).State);
    }

    [Fact]
    public async Task The_end_of_ours_is_not_charged_to_an_outside_one_shown_in_the_same_terminal()
    {
        using var s = NewServer();
        await s.AddAsync(new AddonEntry("a-theirs", "watcher", [], Outside: true), replace: false);
        var ours = (await s.AddAsync(Lane(), replace: false)).ProcessId!;
        _host.AlsoTagged = (ours, SupervisedKind.OutsideTag("a-theirs"));
        Assert.All((await s.ListAsync()).Addons, a => Assert.Equal(ours, a.ProcessId));
        _host.Exit(ours, 1, null);
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (s.PendingExitsForTests == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the exit was not seen");
            await Task.Delay(10);
        }
        await s.ReconcileAsync();
        var states = (await s.ListAsync()).Addons.ToDictionary(a => a.Name, a => a.State);
        Assert.Equal((AddonStates.Ended, AddonStates.Backoff), (states["a-theirs"], states["lane"]));
    }

    [Fact]
    public async Task One_that_ended_and_was_removed_while_no_server_ran_starts_when_it_is_declared_again()
    {
        using (var s = NewServer())
        {
            await s.AddAsync(Lane(RestartRules.Never), replace: false);
            await EndsAsync(s, 0);
        }
        File.Delete(ConfigPath);
        using var next = NewServer();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Running, (await next.AddAsync(Lane(RestartRules.Never), replace: false)).State);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)] // with a notice, which the empty read takes back
    public async Task Never_is_not_run_again_when_the_first_read_finds_the_file_empty(int code)
    {
        using (var s = NewServer())
        {
            await s.AddAsync(Lane(RestartRules.Never), replace: false);
            await EndsAsync(s, code);
        }
        var text = await File.ReadAllTextAsync(ConfigPath);
        await File.WriteAllTextAsync(ConfigPath, ""); // an editor is writing it
        using var next = NewServer();
        await next.ReconcileAsync();
        await File.WriteAllTextAsync(ConfigPath, text);
        await next.ReconcileAsync();
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Ended, (await ViewAsync(next)).State);
        Assert.Single(_host.Spawns);
    }

    [Fact]
    public async Task Stopped_during_a_slow_start_and_turned_on_in_the_file_it_runs()
    {
        _host.Slow = "";
        using var s = NewServer();
        await s.AddAsync(Lane(RestartRules.Never), replace: false);
        var text = await File.ReadAllTextAsync(ConfigPath);
        await s.SetEnabledAsync("lane", false);
        _host.Slow = _host.Live("service:lane"); // it starts after all, and is ended
        await s.ReconcileAsync();
        Assert.Empty(_host.AllTagged());
        await File.WriteAllTextAsync(ConfigPath, text);
        await s.ReconcileAsync();
        await s.ReconcileAsync();
        Assert.Equal(AddonStates.Running, (await ViewAsync(s)).State);
        Assert.Single(_host.Spawns);
    }

    [Fact]
    public async Task An_outside_one_of_another_machine_shows_no_terminal_here()
    {
        using var s = NewServer();
        await s.AddAsync(Lane() with { Outside = true }, replace: false);
        _host.Live(SupervisedKind.OutsideTag("lane"));
        Assert.NotNull((await ViewAsync(s)).ProcessId);
        await s.AddAsync(Lane() with { Outside = true, Host = "other-box" }, replace: true);
        var view = await ViewAsync(s);
        Assert.Equal((AddonStates.OtherHost, null), (view.State, view.ProcessId));
    }

    [Fact]
    public void A_name_has_no_newline_at_its_end()
    {
        Assert.True(SupervisedKind.Service.IsValidName("lane"));
        Assert.False(SupervisedKind.Service.IsValidName("lane\n"));
    }

    [Fact]
    public void The_file_says_everything_a_service_is_and_holds_one_it_cannot_read()
    {
        AddonEntry[] entries =
        [
            new("lane", "agent", ["--loop"], Cwd: "~/work", Restart: RestartRules.OnFailure, Cores: 1, MemoryMb: 512),
            new("theirs", "agent", [], Enabled: false, Service: false, Outside: true),
        ];
        var text = AddonConfigFile.Format(entries, kind: SupervisedKind.Service);
        var read = AddonConfigFile.Parse(text, SupervisedKind.Service);
        Assert.Empty(read.Problems);
        Assert.Equal(entries.Select(e => e.Stamp), read.Entries.Select(e => e.Stamp));
        Assert.Equal(("~/work", RestartRules.OnFailure, false), (read.Entries[0].Cwd, read.Entries[0].Restart, read.Entries[0].Outside));
        Assert.True(read.Entries[1].Outside);

        var bad = AddonConfigFile.Parse("service \"a\" {\n command \"x\"\n restart \"sometimes\"\n}\nservice \"b\" {\n command \"x\"\n cwd \"work\"\n}", SupervisedKind.Service);
        Assert.Empty(bad.Entries);
        Assert.Equal(2, bad.Problems.Count);
        Assert.True(bad.Declares("a") && bad.Declares("b"));
    }

    // ---- who may ask -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_terminal_may_name_one_that_others_supervise_but_not_make_anything_run_unasked()
    {
        using var s = NewServer();
        var asked = new List<string>();
        var started = new HashSet<(string, string)>();
        string terminal = "t-" + Guid.NewGuid().ToString("N"), other = "t-" + Guid.NewGuid().ToString("N");
        var handler = new ServiceRpcHandler(s, new HookedSources
        {
            AskUser = (_, _, title, md, _) => { asked.Add(title + "\n" + md); return Task.FromResult(UserConsent.Outcome.Declined); },
            IsStartedBy = (pid, by) => started.Contains((pid, by)),
            LocateTerminal = who => who == "%7" ? new(new BeagleTerm.SessionServer.Posts.PostTerminal(other, "lane")) : TerminalReference.Answer.Unknown(who),
            MarkOutside = (pid, tag) => { _host.Live(tag); return true; },
        });
        var token = ProcessTokens.Issue(terminal);
        try
        {
            var c = NewClient();
            Assert.Equal("no-identity", Reason(await CallAsync(handler, c, "service.add", new { name = "lane", command = "agent", supervisedBy = "outside" })));
            Assert.Null(Reason(await CallAsync(handler, c, "service.add", new { name = "lane", command = "agent", supervisedBy = "outside", callerToken = token })));
            Assert.Empty(asked);

            Assert.Equal("not-yours", Reason(await CallAsync(handler, c, "service.attach", new { name = "lane", terminal = "%7", callerToken = token })));
            Assert.Equal("no-terminal", Reason(await CallAsync(handler, c, "service.attach", new { name = "lane", terminal = "%9", callerToken = token })));
            started.Add((other, terminal));
            var attached = await CallAsync(handler, c, "service.attach", new { name = "lane", terminal = "%7", callerToken = token });
            var shown = attached.GetProperty("result").GetProperty("service");
            Assert.Equal(("running", "outside"), (shown.GetProperty("state").GetString(), shown.GetProperty("supervisedBy").GetString()));

            // Everything that makes a program run here is the user's to allow, in every word of it.
            Assert.Equal("user-declined", Reason(await CallAsync(handler, c, "service.add",
                new { name = "lane", command = "watcher", replace = true, callerToken = token })));
            Assert.Equal("user-declined", Reason(await CallAsync(handler, c, "service.add",
                new { name = "mine", command = "watcher", cwd = "~/work", restart = "on-failure", callerToken = token })));
            Assert.Equal(2, asked.Count);
            Assert.Contains("\"~/work\"", asked[1]);
            Assert.Contains("started again if it fails", asked[1]);
            // The health command of its recycling is run too; one that cannot be shown cannot be asked about.
            Assert.Equal("user-declined", Reason(await CallAsync(handler, c, "service.add",
                new { name = "mine", command = "watcher", recycle = new { mem = "1g", health = "curl -fs localhost/up" }, callerToken = token })));
            Assert.Contains("curl -fs localhost/up", asked[2]);
            Assert.Contains("`mem 1g`", asked[2]);
            Assert.Equal("literal-secret", Reason(await CallAsync(handler, c, "service.add",
                new { name = "mine", command = "watcher", recycle = new { health = "check --token abcdef123456" }, callerToken = token })));
            Assert.Equal(3, asked.Count);
            // Turned on by a terminal, one that you declared yourself is held to the same.
            await s.AddAsync(new AddonEntry("yours", "watcher", [], Enabled: false, Recycle: new RecycleRules(Health: "curl 'x' && echo +1 > log")), replace: false);
            await s.AddAsync(new AddonEntry("hidden", "watcher", [], Enabled: false, Recycle: new RecycleRules(Health: "check --token abcdef123456")), replace: false);
            Assert.Equal("user-declined", Reason(await CallAsync(handler, c, "service.start", new { name = "yours", callerToken = token })));
            Assert.Contains("\"curl 'x' && echo +1 > log\"", asked[3]);
            Assert.Equal("literal-secret", Reason(await CallAsync(handler, c, "service.start", new { name = "hidden", callerToken = token })));
            Assert.Equal(4, asked.Count);
            // Only what JSON escaped is shown plain: a text that looks like an escape stays what it is.
            Assert.Contains("\"\\\\u0027 \\u202E\"", SupervisedRpcHandler.CommandBlock(["\\u0027 \u202E"]));
            Assert.Equal("outside", Reason(await CallAsync(handler, c, "service.stop", new { name = "lane", callerToken = token })));
            Assert.Empty(_host.Spawns);
        }
        finally { ProcessTokens.Revoke(terminal); }
    }

    [Fact]
    public async Task The_window_adds_stops_and_starts_one_and_bad_words_are_refused()
    {
        using var s = NewServer();
        var handler = new ServiceRpcHandler(s);
        var c = NewWindow();
        foreach (var (reason, args) in new (string, object)[]
                 {
                     ("bad-name", new { name = new string('a', 41), command = "watcher" }),
                     ("bad-cwd", new { name = "a", command = "watcher", cwd = "work" }),
                     ("bad-restart", new { name = "a", command = "watcher", restart = "sometimes" }),
                     ("bad-supervisor", new { name = "a", command = "watcher", supervisedBy = "me" }),
                     ("bad-recycle", new { name = "a", command = "watcher", recycle = new { mem = "lots" } }),
                     ("bad-recycle", new { name = "a", command = "watcher", recycle = "24h" }),
                     ("bad-recycle", new { name = "a", command = "watcher", recycle = new { mem = "1g" }, booking = false }),
                     ("bad-recycle", new { name = "a", command = "watcher", recycle = new { mem = "1g" }, supervisedBy = "outside" }),
                 })
            Assert.Equal(reason, Reason(await CallAsync(handler, c, "service.add", args)));

        Assert.Null(Reason(await CallAsync(handler, c, "service.add", new { name = "a", command = "watcher", cwd = "~/work" })));
        Assert.Equal(Path.Combine("/home/u", "work"), Assert.Single(_host.Folders));
        var stopped = await CallAsync(handler, c, "service.stop", new { name = "a" });
        Assert.Equal("stopped", stopped.GetProperty("result").GetProperty("service").GetProperty("state").GetString());
        Assert.Empty(_host.AllTagged());
        Assert.Null(Reason(await CallAsync(handler, c, "service.start", new { name = "a" })));
        var listed = (await CallAsync(handler, c, "service.list", new { })).GetProperty("result").GetProperty("services");
        Assert.Equal("running", Assert.Single(listed.EnumerateArray()).GetProperty("state").GetString());
    }

    private static ProgramStatusRecord Word(string state, string? msg = null, string? kind = null) =>
        new(null, state, kind, null, "watcher", null, msg, new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc), ProgramStatusProtocol.SourceOsc7501);

    [Fact]
    public async Task What_it_says_of_itself_is_listed_and_without_a_word_it_is_just_running()
    {
        using var s = NewServer();
        var id = (await s.AddAsync(Lane(), replace: false)).ProcessId!;
        var c = NewWindow();
        async Task<System.Text.Json.JsonElement> ListedAsync() => Assert.Single((await CallAsync(new ServiceRpcHandler(s), c, "service.list", new { }))
            .GetProperty("result").GetProperty("services").EnumerateArray());

        Assert.False((await ListedAsync()).TryGetProperty("says", out _)); // a reply leaves out what is null
        _host.Words[id] = Word("idle", "waits for a review of PR 12");
        var listed = await ListedAsync();
        Assert.Equal("running", listed.GetProperty("state").GetString());
        Assert.Equal("waits for a review of PR 12", listed.GetProperty("says").GetProperty("msg").GetString());
    }

    [Fact]
    public async Task Only_an_error_it_reports_raises_a_notice_once_and_it_goes_with_the_error()
    {
        using var s = NewServer();
        var id = (await s.AddAsync(Lane(), replace: false)).ProcessId!;
        _host.Notices.Clear();
        foreach (var quiet in new[] { "idle", "working", "done" })
        {
            _host.Words[id] = Word(quiet, "all well");
            await s.ReconcileAsync();
        }
        Assert.Empty(_host.Notices);

        _host.Words[id] = Word("error", "The token was refused");
        await s.ReconcileAsync();
        await s.ReconcileAsync();
        var notice = Assert.Single(_host.Notices);
        Assert.Equal("Service lane reports an error", notice.Title);
        Assert.Contains("The token was refused", notice.Body);

        // It tries again and fails again, with other words: the same trouble, and no news.
        _host.Words[id] = Word("working");
        await s.ReconcileAsync();
        _host.Words[id] = Word("error", "Try 2: the token was refused");
        await s.ReconcileAsync();
        Assert.Single(_host.Notices);
        Assert.Contains("Try 2", Assert.Single(_host.Amended));

        _host.Words[id] = Word("working");
        await s.ReconcileAsync();
        Assert.Single(_host.Notices);
        _time.Advance(AddonSupervisor.ErrorHold);
        await s.ReconcileAsync();
        Assert.Null(_host.Notices[^1].Title);
        Assert.Equal(2, _host.Notices.Count);
    }

    [Fact]
    public async Task The_error_of_one_that_something_else_restarts_is_said_once()
    {
        using var s = NewServer();
        var id = _host.Live(SupervisedKind.OutsideTag("lane"));
        await s.AddAsync(Lane() with { Outside = true }, replace: false);
        Assert.Contains(SupervisedKind.OutsideTag("lane"), _host.OutsideKept!);
        _host.Notices.Clear();
        _host.Words[id] = Word("error", "no disk");
        for (var i = 0; i < 3; i++)
        {
            await s.ReconcileAsync();
            await s.ListAsync();
        }
        Assert.NotNull(Assert.Single(_host.Notices).Title);
        await s.RemoveAsync("lane");
        Assert.Empty(_host.OutsideKept!);
    }

    [Fact]
    public async Task A_start_of_one_in_error_says_the_error_again()
    {
        using var s = NewServer();
        var id = (await s.AddAsync(Lane(), replace: false)).ProcessId!;
        _host.Words[id] = Word("error", "no disk");
        await s.ReconcileAsync();
        await s.SetEnabledAsync("lane", true);
        await s.ReconcileAsync();
        Assert.NotNull(_host.Notices[^1].Title);
    }

    [Fact]
    public async Task A_progress_bar_in_its_error_colour_is_no_report_and_a_secret_is_not_shown()
    {
        using var s = NewServer();
        var id = (await s.AddAsync(Lane(), replace: false)).ProcessId!;
        _host.Notices.Clear();
        _host.Words[id] = Word("error", "no disk") with { Source = ProgramStatusProtocol.SourceOsc94 };
        await s.ReconcileAsync();
        Assert.Empty(_host.Notices);
        const string key = "ghp_0123456789abcdefghijklmnopqrstuvwxyzAB";
        _host.Words[id] = Word("idle", "login with " + key + " refused");
        Assert.DoesNotContain(key, (await ViewAsync(s)).Says!.Msg);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_notice_of_its_error_goes_when_it_is_stopped_or_removed(bool removed)
    {
        using var s = NewServer();
        var id = (await s.AddAsync(Lane(), replace: false)).ProcessId!;
        _host.Words[id] = Word("error");
        await s.ReconcileAsync();
        Assert.NotNull(_host.Notices[^1].Title);

        if (removed) await s.RemoveAsync("lane");
        else await s.SetEnabledAsync("lane", false);
        await s.ReconcileAsync();
        Assert.Null(_host.Notices[^1].Title);
    }

    [Fact]
    public async Task A_crash_loop_after_an_error_keeps_its_own_notice()
    {
        using var s = NewServer();
        await s.AddAsync(Lane(), replace: false);
        for (var i = 1; i <= 3; i++)
        {
            _host.Words[(await ViewAsync(s)).ProcessId!] = Word("error", "no disk");
            await s.ReconcileAsync();
            await EndsAsync(s, 1);
            if (i == 3) break;
            _time.Advance(AddonRules.Backoff(i));
            await s.ReconcileAsync();
        }
        await s.ReconcileAsync();
        Assert.Equal(AddonStates.CrashLoop, (await ViewAsync(s)).State);
        Assert.Equal("Service lane keeps crashing", _host.Notices[^1].Title);
    }
}
