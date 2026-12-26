using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Addons;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.SessionServer.StatusItems;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Addons;

/// <summary>
/// The add-on lifecycle (<see cref="AddonSupervisor"/>) on a fake host and clock: started once, taken back (never doubled)
/// after a restart or live upgrade, restarted with a growing wait, stopped and reported after a crash loop, said once when
/// its command is missing — the cases tests/Statewalk/models/checked/addon-lifecycle.kdl models.
/// </summary>
public sealed class AddonSupervisorTests : IDisposable
{
    private readonly string _dir = TestTemp.CreateSubdirectory("bt-addon-").FullName;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeHost _host;

    public AddonSupervisorTests()
    {
        _host = new FakeHost(_time);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string ConfigPath => Path.Combine(_dir, "addons.kdl");
    private string StatePath => Path.Combine(_dir, "addons-state.json");

    private AddonSupervisor NewSupervisor() => new(_host, ConfigPath, new AddonStateFile(StatePath), _time);

    private Task WriteAsync(params AddonEntry[] entries) => AddonConfigFile.WriteAsync(ConfigPath, entries, CancellationToken.None);

    private static AddonEntry Usage(bool enabled = true, params string[] args) =>
        new("ai-usage", "ai-usage", args.Length == 0 ? ["--status"] : args, Enabled: enabled);

    /// <summary>
    /// Lets the supervisor's exit watcher see an exit the fake delivered, then makes a pass. Every caller has just delivered
    /// one, so the wait is for an outcome that is coming: bounded only so a lost one fails (TestTimeouts), never by a
    /// number a loaded runner could overrun.
    /// </summary>
    private static async Task SettleAsync(AddonSupervisor supervisor)
    {
        await WaitForAsync(() => supervisor.PendingExitsForTests > 0, "the add-on's exit to be seen");
        await supervisor.ReconcileAsync();
    }

    private static async Task WaitForAsync(Func<bool> done, string what)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!done())
        {
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException($"timed out waiting for {what}");
            await Task.Delay(10);
        }
    }

    private static async Task<AddonView> ViewAsync(AddonSupervisor s, string name = "ai-usage") =>
        (await s.ListAsync()).Addons.Single(a => a.Name == name);

    [Fact]
    public async Task An_enabled_addon_starts_once_however_many_passes_are_made()
    {
        await WriteAsync(Usage(), new AddonEntry("off", "watcher", [], Enabled: false));
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        await s.ReconcileAsync();
        await s.ReconcileAsync();

        var spawn = Assert.Single(_host.Spawns);
        Assert.Equal("addon:ai-usage", spawn.Tag);
        Assert.Equal(AddonStates.Running, (await ViewAsync(s)).State);
        Assert.Equal(AddonStates.Disabled, (await ViewAsync(s, "off")).State);
    }

    [Fact]
    public async Task A_copy_still_running_after_a_restart_or_live_upgrade_is_taken_back_not_started_again()
    {
        await WriteAsync(Usage());
        var survivor = _host.Live("addon:ai-usage");
        using var s = NewSupervisor();
        await s.ReconcileAsync();

        Assert.Empty(_host.Spawns);
        var view = await ViewAsync(s);
        Assert.Equal((AddonStates.Running, survivor), (view.State, view.ProcessId));

        // And its later crash is seen: the next one is started after the wait, as one.
        _host.Exit(survivor, 1, "boom");
        await SettleAsync(s);
        Assert.Equal(AddonStates.Backoff, (await ViewAsync(s)).State);
    }

    [Fact]
    public async Task Two_running_copies_become_one_the_oldest()
    {
        await WriteAsync(Usage());
        var older = _host.Live("addon:ai-usage");
        _time.Advance(TimeSpan.FromSeconds(1));
        var newer = _host.Live("addon:ai-usage");
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        await WaitForAsync(() => { lock (_host.Stopped) return _host.Stopped.Count > 0; }, "the second copy to be ended");

        Assert.Empty(_host.Spawns);
        Assert.Equal(older, (await ViewAsync(s)).ProcessId);
        Assert.Equal([newer], _host.Stopped);
    }

    [Fact]
    public async Task A_missing_command_is_said_once_and_not_tried_again_until_its_entry_changes()
    {
        _host.Installed.Remove("ai-usage");
        await WriteAsync(Usage());
        using (var s = NewSupervisor())
        {
            await s.ReconcileAsync();
            await s.ReconcileAsync();
            var view = await ViewAsync(s);
            Assert.Equal(AddonStates.Missing, view.State);
            Assert.Contains("is not on this host", view.LastError);
        }
        Assert.Empty(_host.Spawns);
        Assert.Single(_host.Notices, n => n.Title is not null && n.Title.Contains("cannot start"));

        // A restarted server: the same configuration, still missing, still said only once.
        using (var s = NewSupervisor())
        {
            await s.ReconcileAsync();
            Assert.Equal(AddonStates.Missing, (await ViewAsync(s)).State);
        }
        Assert.Single(_host.Notices, n => n.Title is not null);

        // Installed now, but the entry has not changed: it waits for the user.
        _host.Installed.Add("ai-usage");
        using (var s = NewSupervisor())
        {
            await s.ReconcileAsync();
            Assert.Empty(_host.Spawns);
            // The entry changes: tried again, and it starts; the notice is taken back.
            await WriteAsync(Usage(true, "--status", "--compact"));
            await s.ReconcileAsync();
            Assert.Single(_host.Spawns);
            Assert.Equal(AddonStates.Running, (await ViewAsync(s)).State);
            Assert.Equal((string?)null, _host.Notices[^1].Title);
        }
    }

    [Fact]
    public async Task A_crash_is_restarted_after_a_growing_wait()
    {
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        _host.Exit(_host.Spawns[0].ProcessId, 2, "first\nsecond");
        await SettleAsync(s);

        var view = await ViewAsync(s);
        Assert.Equal(AddonStates.Backoff, view.State);
        Assert.Equal(_time.GetUtcNow() + TimeSpan.FromSeconds(5), view.RetryAt);
        Assert.Equal("exited with code 2", view.LastError);
        Assert.Equal("first\nsecond", view.LastOutput);

        _time.Advance(TimeSpan.FromSeconds(4));
        await s.ReconcileAsync();
        Assert.Single(_host.Spawns);
        _time.Advance(TimeSpan.FromSeconds(1));
        await s.ReconcileAsync();
        Assert.Equal(2, _host.Spawns.Count);

        _host.Exit(_host.Spawns[1].ProcessId, 2, null);
        await SettleAsync(s);
        Assert.Equal(_time.GetUtcNow() + TimeSpan.FromSeconds(10), (await ViewAsync(s)).RetryAt);
    }

    [Fact]
    public async Task Three_crashes_in_ten_minutes_stop_it_and_raise_a_notice_with_its_last_output()
    {
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        for (var i = 0; i < 3; i++)
        {
            _host.Exit(_host.Spawns[^1].ProcessId, 1, $"line {i}\nTypeError: cannot read usage");
            await SettleAsync(s);
            _time.Advance(TimeSpan.FromSeconds(30));
            await s.ReconcileAsync();
        }

        Assert.Equal(3, _host.Spawns.Count);
        var view = await ViewAsync(s);
        Assert.Equal(AddonStates.CrashLoop, view.State);
        var notice = _host.Notices.Last(n => n.Title is not null);
        Assert.Contains("ai-usage", notice.Title);
        Assert.Contains("TypeError: cannot read usage", notice.Body);

        // Stopped for good: time passing starts nothing; a restart by the user does.
        _time.Advance(TimeSpan.FromHours(1));
        await s.ReconcileAsync();
        Assert.Equal(3, _host.Spawns.Count);
        var restarted = await s.RestartAsync("ai-usage");
        Assert.Equal(AddonStates.Running, restarted.State);
        Assert.Equal(4, _host.Spawns.Count);
    }

    [Fact]
    public async Task Crashes_spread_over_more_than_ten_minutes_are_not_a_loop_and_a_long_run_resets_the_wait()
    {
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        for (var i = 0; i < 4; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(11));
            _host.Exit(_host.Spawns[^1].ProcessId, 1, null);
            await SettleAsync(s);
            var view = await ViewAsync(s);
            Assert.Equal(AddonStates.Backoff, view.State);
            Assert.Equal(_time.GetUtcNow() + AddonRules.FirstBackoff, view.RetryAt);
            _time.Advance(AddonRules.FirstBackoff);
            await s.ReconcileAsync();
        }
    }

    [Fact]
    public async Task An_addon_that_ends_while_the_server_stops_is_not_a_crash()
    {
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        _host.Stopping = true;
        _host.Exit(_host.Spawns[0].ProcessId, 129, null);
        await SettleAsync(s);
        _host.Stopping = false;

        var view = await ViewAsync(s);
        Assert.NotEqual(AddonStates.Backoff, view.State);
        Assert.Null(view.LastError);
    }

    [Theory]
    [InlineData("switch")]          // turned off here
    [InlineData("off-while-down")]  // turned off in the file while no server ran
    [InlineData("gone-while-down")] // its entry taken out meanwhile
    [InlineData("moved-while-down")] // given to another machine meanwhile
    public async Task What_need_not_work_any_more_is_not_reported_as_broken(string how)
    {
        _host.Installed.Remove("ai-usage");
        await WriteAsync(Usage());
        using (var s = NewSupervisor())
        {
            await s.ReconcileAsync();
            Assert.NotNull(_host.Notices.Last(n => n.Name == "ai-usage").Title);
            if (how == "switch") await s.SetEnabledAsync("ai-usage", false);
        }
        if (how == "off-while-down") await WriteAsync(Usage() with { Enabled = false });
        if (how == "gone-while-down") await WriteAsync();
        if (how == "moved-while-down") await WriteAsync(Usage() with { Host = "some-other-box" });
        using var next = NewSupervisor();
        await next.ReconcileAsync();
        Assert.Null(_host.Notices.Last(n => n.Name == "ai-usage").Title);

        // Wanted again and still not there: said again.
        await WriteAsync(Usage());
        await next.ReconcileAsync();
        await next.ReconcileAsync();
        Assert.Equal(2, _host.Notices.Count(n => n.Name == "ai-usage" && n.Title is not null));
    }

    [Theory]
    [InlineData(true)]  // mended in the file while no server ran
    [InlineData(false)] // left as it was
    public async Task A_crash_loop_is_reported_until_its_entry_changes_also_while_no_server_runs(bool mended)
    {
        await WriteAsync(Usage());
        using (var s = NewSupervisor())
        {
            await s.ReconcileAsync();
            for (var i = 0; i < 3; i++)
            {
                _host.Exit(_host.Spawns[^1].ProcessId, 1, "TypeError: cannot read usage");
                await SettleAsync(s);
                _time.Advance(TimeSpan.FromSeconds(30));
                await s.ReconcileAsync();
            }
            Assert.Equal(AddonStates.CrashLoop, (await ViewAsync(s)).State);
        }
        if (mended) await WriteAsync(Usage(true, "--status", "--compact"));
        using var next = NewSupervisor();
        await next.ReconcileAsync();
        Assert.Equal(mended ? AddonStates.Running : AddonStates.CrashLoop, (await ViewAsync(next)).State);
        Assert.Equal(mended, _host.Notices.Last(n => n.Name == "ai-usage").Title is null);
    }

    [Fact]
    public async Task Disable_ends_it_and_enable_starts_it_again()
    {
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        var first = _host.Spawns[0].ProcessId;

        var off = await s.SetEnabledAsync("ai-usage", false);
        Assert.Equal(AddonStates.Disabled, off.State);
        Assert.Contains(first, _host.Stopped);
        Assert.False(AddonConfigFile.Read(ConfigPath).Entries.Single().Enabled);

        var on = await s.SetEnabledAsync("ai-usage", true);
        Assert.Equal(AddonStates.Running, on.State);
        Assert.Equal(2, _host.Spawns.Count);
    }

    [Fact]
    public async Task Add_writes_the_file_and_starts_it_and_refuses_a_second_of_the_same_name()
    {
        using var s = NewSupervisor();
        var added = await s.AddAsync(new AddonEntry("feed", "watcher", ["--every", "5s"]), replace: false);
        Assert.Equal(AddonStates.Running, added.State);
        Assert.Equal("watcher --every 5s", added.Command);
        var refusal = await Assert.ThrowsAsync<AddonRefusal>(() => s.AddAsync(new AddonEntry("FEED", "x", []), replace: false));
        Assert.Equal("exists", refusal.Reason);

        await s.RemoveAsync("feed");
        Assert.Empty((await s.ListAsync()).Addons);
        Assert.Contains(added.ProcessId!, _host.Stopped);
    }

    [Fact]
    public async Task An_addon_for_another_machine_is_listed_and_never_started()
    {
        await WriteAsync(Usage() with { Host = "some-other-box" }, new AddonEntry("here", "watcher", [], Host: "THIS-BOX"));
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        Assert.Equal(AddonStates.OtherHost, (await ViewAsync(s)).State);
        Assert.Equal("addon:here", Assert.Single(_host.Spawns).Tag);
    }

    [Fact]
    public async Task It_asks_for_a_service_booking_at_its_floor_and_none_when_started_directly()
    {
        await WriteAsync(Usage(), new AddonEntry("direct", "watcher", ["-v"], Service: false),
            new AddonEntry("big", "watcher", [], Cores: 0.5, MemoryMb: 512));
        using var s = NewSupervisor();
        await s.ReconcileAsync();

        // The program as resolved on this host, its own args: how it is booked is the daemon's one decision (LaunchBooking).
        var booked = _host.Spawns.Single(sp => sp.Name == "ai-usage");
        Assert.Equal(("/bin/ai-usage", new AddonBooking(0.05, 128)), (booked.Command, booked.Booking));
        Assert.Equal(["--status"], booked.Args);
        Assert.Equal(new AddonBooking(0.5, 512), _host.Spawns.Single(sp => sp.Name == "big").Booking);
        var direct = _host.Spawns.Single(sp => sp.Name == "direct");
        Assert.Equal("/bin/watcher", direct.Command);
        Assert.Equal(["-v"], direct.Args);
        Assert.Null(direct.Booking);
    }

    [Fact]
    public async Task A_deferred_start_is_asked_again_and_is_not_a_crash()
    {
        _host.Defer = true;
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        var view = await ViewAsync(s);
        Assert.Equal((AddonStates.Waiting, 0, (string?)null), (view.State, view.RecentCrashes, view.LastError));

        _host.Defer = false;
        _time.Advance(AddonRules.DrainRetry);
        await s.ReconcileAsync();
        Assert.Equal(AddonStates.Running, (await ViewAsync(s)).State);
    }

    [Fact]
    public async Task A_start_nobody_can_be_sure_of_is_said_once_and_waits_for_the_user()
    {
        _host.Unsure = true;
        await WriteAsync(Usage());
        using (var s = NewSupervisor())
        {
            for (var i = 0; i < 3; i++)
            {
                await s.ReconcileAsync();
                _time.Advance(TimeSpan.FromHours(1));
            }
            Assert.Equal((AddonStates.Unsure, 0), ((await ViewAsync(s)).State, (await ViewAsync(s)).RecentCrashes));
        }
        using var next = NewSupervisor(); // nor does the next server start it
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Unsure, (await ViewAsync(next)).State);
        Assert.Equal(1, _host.Asked);
        Assert.Single(_host.Notices, n => n.Title is not null);

        // The user's restart took the notice away: the same doubt after it is said again.
        await next.RestartAsync("ai-usage");
        await next.ReconcileAsync();
        Assert.Equal((AddonStates.Unsure, 2), ((await ViewAsync(next)).State, _host.Asked));
        Assert.NotNull(_host.Notices[^1].Title);

        _host.Unsure = false;
        await next.RestartAsync("ai-usage");
        await next.ReconcileAsync();
        Assert.Equal(AddonStates.Running, (await ViewAsync(next)).State);
        Assert.Null(_host.Notices[^1].Title);
    }

    [Fact]
    public async Task A_copy_that_turns_up_settles_a_start_nobody_could_be_sure_of()
    {
        _host.Unsure = true;
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        var there = _host.Live(AddonRules.Tag("ai-usage"));
        await s.ReconcileAsync();
        var view = Assert.Single((await s.ListAsync()).Addons);
        Assert.Equal((AddonStates.Running, there), (view.State, view.ProcessId));
        Assert.Equal(1, _host.Asked);
        Assert.Null(_host.Notices[^1].Title);
    }

    [Fact]
    public async Task The_record_an_earlier_server_left_for_its_process_is_taken()
    {
        await WriteAsync(Usage());
        using (var s = NewSupervisor()) await s.ReconcileAsync();
        var first = _host.Spawns[0].ProcessId;
        _host.Exit(first, 0, null); // the old server's stop ended it
        using (var s = NewSupervisor()) await s.ReconcileAsync();
        Assert.Contains(first, _host.ForgottenCuts);
    }

    // ---- a file that cannot be used is not a removal ---------------------------------------------------------------

    private static readonly string Broken = "addon \"ai-usage\" {\n    command \"ai-usage\"\n"; // the closing brace not saved yet

    [Fact]
    public async Task A_file_that_does_not_parse_keeps_every_running_addon_and_its_record_and_says_so()
    {
        await WriteAsync(Usage(), new AddonEntry("feed", "watcher", []));
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        Assert.Equal(2, _host.Spawns.Count);

        await File.WriteAllTextAsync(ConfigPath, Broken);
        await s.ReconcileAsync();
        await s.ReconcileAsync();

        lock (_host.Stopped) Assert.Empty(_host.Stopped);
        var (addons, problems) = await s.ListAsync();
        Assert.Equal([AddonStates.Running, AddonStates.Running], addons.Select(a => a.State));
        Assert.NotEmpty(problems);
        Assert.Contains("ai-usage", new AddonStateFile(StatePath).Load().Keys);
        var notice = _host.Notices.Last(n => n.Name == AddonSupervisor.FileNoticeName);
        Assert.Contains("addons.kdl", notice.Title);
        // Settings cannot rewrite it from the nothing that read: it is refused, never replaced.
        Assert.Equal("unreadable", (await Assert.ThrowsAsync<AddonRefusal>(() => s.SetEnabledAsync("feed", false))).Reason);
        Assert.Equal(Broken, await File.ReadAllTextAsync(ConfigPath));

        // Fixed: the notice is taken back and nothing was restarted.
        await WriteAsync(Usage(), new AddonEntry("feed", "watcher", []));
        await s.ReconcileAsync();
        Assert.Null(_host.Notices.Last(n => n.Name == AddonSupervisor.FileNoticeName).Title);
        Assert.Equal(2, _host.Spawns.Count);
        lock (_host.Stopped) Assert.Empty(_host.Stopped);
    }

    [Fact]
    public async Task A_file_too_large_to_read_keeps_every_running_addon()
    {
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        await s.ReconcileAsync();

        await File.WriteAllTextAsync(ConfigPath, "// " + new string('x', AddonConfigFile.MaxBytes) + "\n");
        await s.ReconcileAsync();
        await s.ReconcileAsync();

        lock (_host.Stopped) Assert.Empty(_host.Stopped);
        Assert.Equal(AddonStates.Running, (await ViewAsync(s)).State);
    }

    [Fact]
    public async Task An_entry_with_a_problem_holds_its_running_copy_as_it_was()
    {
        await WriteAsync(Usage(), new AddonEntry("feed", "watcher", []));
        using var s = NewSupervisor();
        await s.ReconcileAsync();

        // The user is editing ai-usage's command: the line is gone for a moment.
        await File.WriteAllTextAsync(ConfigPath, "addon \"ai-usage\" { args \"--status\" }\naddon \"feed\" { command \"watcher\" }\n");
        await s.ReconcileAsync();
        await s.ReconcileAsync();

        lock (_host.Stopped) Assert.Empty(_host.Stopped);
        var (addons, problems) = await s.ListAsync();
        Assert.Equal(AddonStates.Running, addons.Single(a => a.Name == "ai-usage").State);
        Assert.Contains(problems, p => p.Contains("no command"));
    }

    [Fact]
    public async Task A_file_caught_mid_write_ends_nothing_and_a_removal_is_taken_once_it_reads_the_same_again()
    {
        await WriteAsync(Usage(), new AddonEntry("feed", "watcher", []));
        using var s = NewSupervisor();
        await s.ReconcileAsync();

        // An editor truncates, then writes: the pass in between sees an empty file.
        await File.WriteAllTextAsync(ConfigPath, "");
        await s.ReconcileAsync();
        await WriteAsync(Usage(), new AddonEntry("feed", "watcher", []));
        await s.ReconcileAsync();
        lock (_host.Stopped) Assert.Empty(_host.Stopped);
        Assert.Equal(2, _host.Spawns.Count);

        // A real removal by hand: the file still says it on the next look, and then it is ended.
        await WriteAsync(Usage());
        await s.ReconcileAsync();
        lock (_host.Stopped) Assert.Empty(_host.Stopped);
        await s.ReconcileAsync();
        var feed = _host.Spawns.Single(sp => sp.Name == "feed").ProcessId;
        await WaitForAsync(() => { lock (_host.Stopped) return _host.Stopped.Contains(feed); }, "the removed add-on to be ended");
        Assert.DoesNotContain((await s.ListAsync()).Addons, a => a.Name == "feed");
    }

    // ---- a restart whose stop ran out of time -------------------------------------------------------------------------

    [Fact]
    public async Task A_copy_still_dying_after_a_restart_is_never_taken_back_and_the_new_one_starts_once_it_has_gone()
    {
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        var old = _host.Spawns[0].ProcessId;

        _host.Linger = true; // the stop's wait runs out with it still alive (and still tagged)
        var restarted = await s.RestartAsync("ai-usage");
        Assert.NotEqual(old, restarted.ProcessId);
        Assert.Equal(AddonStates.Stopping, restarted.State);
        await s.ReconcileAsync();
        Assert.Single(_host.Spawns);
        Assert.Null((await ViewAsync(s)).ProcessId);

        _host.Exit(old, null, null);
        await s.ReconcileAsync();
        Assert.Equal(2, _host.Spawns.Count);
        var view = await ViewAsync(s);
        Assert.Equal((AddonStates.Running, _host.Spawns[1].ProcessId), (view.State, view.ProcessId));
    }

    // ---- what a server that takes over ends, and how a stop is told -----------------------------------------------------

    [Fact]
    public async Task A_copy_that_outlived_its_server_is_ended_when_its_addon_was_turned_off_or_removed_meanwhile()
    {
        await WriteAsync(Usage(enabled: false));
        var off = _host.Live("addon:ai-usage");
        var gone = _host.Live("addon:removed-one");
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        await WaitForAsync(() => { lock (_host.Stopped) return _host.Stopped.Count >= 2; }, "both survivors to be ended");

        Assert.Equal(new[] { off, gone }.Order(), _host.Stopped.Order());
        Assert.Empty(_host.Spawns);
        Assert.Equal(AddonStates.Disabled, (await ViewAsync(s)).State);
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_at_start_ends_no_survivor()
    {
        await File.WriteAllTextAsync(ConfigPath, "addon \"ai-usage\" {");
        _host.Live("addon:ai-usage");
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        await s.ReconcileAsync();
        Assert.Empty(_host.Stopped);
    }

    [SkippableFact]
    public async Task A_directory_that_cannot_be_read_just_now_ends_no_survivor()
    {
        Skip.If(OperatingSystem.IsWindows() || Environment.UserName == "root", "needs Unix modes that bind this account");
        await WriteAsync(Usage());
        _host.Live("addon:ai-usage");
        File.SetUnixFileMode(_dir, UnixFileMode.None);
        try
        {
            Assert.False(AddonConfigFile.Read(ConfigPath).Usable);
            using var s = NewSupervisor();
            await s.ReconcileAsync();
            await s.ReconcileAsync();
            Assert.Empty(_host.Stopped);
        }
        finally { File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public async Task A_stop_that_ran_out_of_time_is_said_and_asked_again()
    {
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        var pid = _host.Spawns[0].ProcessId;

        _host.Linger = true;
        Assert.Equal(AddonStates.Stopping, (await s.SetEnabledAsync("ai-usage", false)).State);
        Assert.Equal([pid], _host.Stopped);
        await s.ReconcileAsync();
        Assert.Equal([pid], _host.Stopped); // not asked on every pass

        _time.Advance(AddonRules.StopRetry);
        await s.ReconcileAsync();
        Assert.Equal([pid, pid], _host.Stopped);
        Assert.Equal(AddonStates.Stopping, (await ViewAsync(s)).State);

        _host.Exit(pid, null, null);
        await s.ReconcileAsync();
        Assert.Equal(AddonStates.Disabled, (await ViewAsync(s)).State);
    }

    [Fact]
    public async Task A_name_that_changes_only_in_case_is_the_same_addon()
    {
        await WriteAsync(Usage());
        using (var s = NewSupervisor()) await s.ReconcileAsync();
        await WriteAsync(Usage() with { Name = "AI-Usage" });
        using var next = NewSupervisor();
        await next.ReconcileAsync();
        Assert.Single(_host.Spawns);
        Assert.Equal(AddonStates.Running, (await ViewAsync(next, "AI-Usage")).State);
    }

    [Fact]
    public async Task What_it_runs_and_what_it_printed_are_shown_without_their_secrets()
    {
        await WriteAsync(new AddonEntry("ai-usage", "ai-usage", ["--api-key", "-hunter2", "--token=tok-xyzzy", "--status", "sk-ant-REDACTED"]));
        using var s = NewSupervisor();
        for (var i = 0; i < 3; i++)
        {
            await s.ReconcileAsync();
            _host.Exit(_host.Spawns[^1].ProcessId, 1, "using password=swordfish99\nboom");
            await SettleAsync(s);
            _time.Advance(TimeSpan.FromMinutes(1));
        }
        var view = await ViewAsync(s);
        Assert.Equal("ai-usage --api-key [redacted] --token=[redacted] --status [redacted]", view.Command);
        Assert.Contains("boom", view.LastOutput);
        var said = string.Join('\n', _host.Notices.Select(n => n.Body)) + view.LastOutput + await File.ReadAllTextAsync(StatePath);
        foreach (var secret in new[] { "hunter2", "tok-xyzzy", "swordfish99", "sk-ant-REDACTED" }) Assert.DoesNotContain(secret, said);
        // The program itself is given them.
        Assert.Contains("-hunter2", _host.Spawns[0].Args);
    }

    [Fact]
    public async Task An_add_that_would_make_the_file_unreadable_is_refused_and_changes_nothing()
    {
        using var s = NewSupervisor();
        var big = Enumerable.Repeat(new string('x', 1024), AddonEntry.MaxArgs).ToArray();
        var added = 0;
        var refusal = await Assert.ThrowsAsync<AddonRefusal>(async () =>
        {
            for (; added < AddonEntry.MaxAddons; added++) await s.AddAsync(new AddonEntry("a" + added, "watcher", big), replace: false);
        });
        Assert.Equal("too-large", refusal.Reason);
        var read = AddonConfigFile.Read(ConfigPath);
        Assert.Empty(read.Problems);
        Assert.Equal(added, read.Entries.Count);
        Assert.False((await s.SetEnabledAsync("a0", false)).Enabled); // still editable
    }

    // ---- the wire: who is said, and the booking's bounds --------------------------------------------------------------

    private sealed record Wire(ServerClient Client, MemoryStream Out);

    private static Wire NewClient()
    {
        var output = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        client.SetAuthenticated();
        return new Wire(client, output);
    }

    private static long _ids = 1000;

    private static async Task<JsonElement> CallAsync(AddonRpcHandler handler, Wire c, string method, object args)
    {
        var id = Interlocked.Increment(ref _ids);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(id, method, args))!;
        await handler.HandleAsync(method, c.Client, request, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        foreach (var line in Encoding.UTF8.GetString(c.Out.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var root = JsonDocument.Parse(line).RootElement;
            if (root.TryGetProperty("id", out var rid) && rid.ValueKind == JsonValueKind.Number && rid.GetInt64() == id) return root.Clone();
        }
        throw new Xunit.Sdk.XunitException($"no reply to {method}");
    }

    private static string? Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) && e.TryGetProperty("data", out var d) && d.TryGetProperty("reason", out var r) ? r.GetString() : null;

    private static Wire NewWindow()
    {
        var w = NewClient();
        Assert.True(w.Client.TryDeclareWindow());
        return w;
    }

    /// <summary>A handler whose user answers what <paramref name="answer"/> says, and the questions it was asked.</summary>
    private AddonRpcHandler NewHandler(AddonSupervisor s, Func<bool> answer, List<string> asked, HookedSources? sources = null) => new(s, new HookedSources
    {
        NameOf = _ => "build shell",
        AskUser = (_, _, title, md, _) => { asked.Add(title + "\n" + md); return Task.FromResult(answer()); },
        StatusItems = sources?.StatusItems ?? (() => []),
        StatusCommands = sources?.StatusCommands ?? (() => []),
        OperationOf = sources?.OperationOf ?? (_ => null),
        Agents = sources?.Agents,
    });

    [Fact]
    public async Task What_starts_with_the_server_is_the_users_to_choose()
    {
        using var s = NewSupervisor();
        var asked = new List<string>();
        var allow = false;
        var handler = NewHandler(s, () => allow, asked);
        var terminal = Guid.NewGuid().ToString("N");
        var token = ProcessTokens.Issue(terminal);
        try
        {
            // Nobody the daemon knows: refused, nobody asked.
            Assert.Equal("no-identity", Reason(await CallAsync(handler, NewClient(), "addon.add", new { name = "a", command = "watcher" })));
            Assert.Empty(asked);

            // A terminal: the user is asked, shown every word, and anything but Allow changes nothing.
            var c = NewClient();
            var add = new { name = "a", command = "watcher", args = new[] { "--x", "a b" }, callerToken = token };
            Assert.Equal("user-declined", Reason(await CallAsync(handler, c, "addon.add", add)));
            Assert.Contains("\"watcher\" \"--x\" \"a b\"", Assert.Single(asked));
            Assert.Contains("build shell", asked[0]);
            Assert.Empty((await s.ListAsync()).Addons);

            allow = true;
            Assert.Null(Reason(await CallAsync(handler, c, "addon.add", add)));
            Assert.Equal("terminal build shell, allowed by you", (await ViewAsync(s, "a")).Entry!.AddedBy);
            allow = false;
            foreach (var (method, args) in new (string, object)[]
                     {
                         ("addon.disable", new { name = "a", callerToken = token }), ("addon.remove", new { name = "a", callerToken = token }),
                         ("addon.switch", new { id = "program:a", on = false, callerToken = token }),
                         ("addon.add", new { name = "a", command = "watcher", replace = true, callerToken = token }),
                     })
                Assert.Equal("user-declined", Reason(await CallAsync(handler, c, method, args)));
            Assert.Equal(AddonStates.Running, (await ViewAsync(s, "a")).State);
            Assert.Empty(s.Off);

            // The user's own window: never asked.
            var before = asked.Count;
            Assert.Null(Reason(await CallAsync(handler, NewWindow(), "addon.add", new { name = "mine", command = "watcher", about = "Watches" })));
            Assert.Equal(before, asked.Count);
            Assert.Equal(("you, in Settings", "Watches"), ((await ViewAsync(s, "mine")).Entry!.AddedBy, (await ViewAsync(s, "mine")).Entry!.About));
        }
        finally { ProcessTokens.Revoke(terminal); }
    }

    [Fact]
    public async Task The_tbl_command_is_listed_where_it_ships_and_has_one_switch()
    {
        using var s = NewSupervisor();
        var with = new AddonRpcHandler(s, new HookedSources { HasPromptTable = () => true });
        async Task<JsonElement?> Item(AddonRpcHandler h) => (await CallAsync(h, NewWindow(), "addon.hooked", new { })).GetProperty("result").GetProperty("items")
            .EnumerateArray().Where(i => i.GetProperty("id").GetString() == "prompt:tbl").Select(i => (JsonElement?)i).FirstOrDefault();

        Assert.True((await Item(with))!.Value.GetProperty("on").GetBoolean());
        Assert.Null(Reason(await CallAsync(with, NewWindow(), "addon.switch", new { id = "prompt:tbl", on = false })));
        Assert.Contains("prompt:tbl", s.Off);
        Assert.False((await Item(with))!.Value.GetProperty("on").GetBoolean());
        Assert.Null(Reason(await CallAsync(with, NewWindow(), "addon.switch", new { id = "prompt:tbl", on = true })));
        Assert.DoesNotContain("prompt:tbl", s.Off);

        var without = new AddonRpcHandler(s, new HookedSources());
        Assert.Null(await Item(without));
        Assert.Equal("not-found", Reason(await CallAsync(without, NewWindow(), "addon.switch", new { id = "prompt:tbl", on = false })));
    }

    [Fact]
    public async Task The_phone_turns_on_and_off_and_restarts_and_adds_and_removes_nothing()
    {
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        var asked = new List<string>();
        var handler = NewHandler(s, () => false, asked);
        var phone = NewClient();
        Assert.True(phone.Client.TryDeclareWindow(WindowOrigin.Remote));

        Assert.Equal("not-here", Reason(await CallAsync(handler, phone, "addon.add", new { name = "x", command = "watcher" })));
        Assert.Equal("not-here", Reason(await CallAsync(handler, phone, "addon.remove", new { name = "ai-usage" })));
        Assert.Null(Reason(await CallAsync(handler, phone, "addon.switch", new { id = "program:ai-usage", on = false })));
        Assert.Equal(AddonStates.Disabled, (await ViewAsync(s)).State);
        Assert.Null(Reason(await CallAsync(handler, phone, "addon.switch", new { id = "program:ai-usage", on = true })));
        Assert.Null(Reason(await CallAsync(handler, phone, "addon.switch", new { id = "program:ai-usage", restart = true })));
        Assert.Equal(AddonStates.Running, (await ViewAsync(s)).State);
        Assert.Empty(asked);

        // And it is never sent the command as written, only as it is shown.
        var item = (await CallAsync(handler, phone, "addon.hooked", new { })).GetProperty("result").GetProperty("items")[0];
        Assert.False(item.TryGetProperty("edit", out var edit) && edit.ValueKind == JsonValueKind.Object);
    }

    [Fact]
    public async Task What_the_user_allowed_is_what_changes_and_nothing_that_took_its_place_while_they_read()
    {
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        // While the card is up, another window (or an edit) puts something else under the same name.
        Task Swap() => WriteAsync(new AddonEntry("ai-usage", "watcher", ["--other"]));
        var handler = new AddonRpcHandler(s, new HookedSources { AskUser = async (_, _, _, _, _) => { await Swap(); return true; } });
        var terminal = Guid.NewGuid().ToString("N");
        var token = ProcessTokens.Issue(terminal);
        try
        {
            foreach (var (method, args) in new (string, object)[]
                     {
                         ("addon.remove", new { name = "ai-usage", callerToken = token }),
                         ("addon.disable", new { name = "ai-usage", callerToken = token }),
                         ("addon.switch", new { id = "program:ai-usage", on = false, callerToken = token }),
                         ("addon.add", new { name = "ai-usage", command = "watcher", replace = true, callerToken = token }),
                     })
            {
                await WriteAsync(Usage());
                Assert.Equal("changed", Reason(await CallAsync(handler, NewClient(), method, args)));
                Assert.Equal("--other", Assert.Single(AddonConfigFile.Read(ConfigPath).Entries).Args.Single());
            }
        }
        finally { ProcessTokens.Revoke(terminal); }
    }

    [Fact]
    public async Task Turning_on_says_the_secrets_it_is_given_and_an_edit_leaves_it_off()
    {
        await WriteAsync(Usage(enabled: false) with { Secrets = ["OPENAI_API_KEY"] });
        using var s = NewSupervisor();
        var asked = new List<string>();
        var handler = NewHandler(s, () => false, asked);
        var terminal = Guid.NewGuid().ToString("N");
        try
        {
            await CallAsync(handler, NewClient(), "addon.enable", new { name = "ai-usage", callerToken = ProcessTokens.Issue(terminal) });
            Assert.Contains("OPENAI_API_KEY", Assert.Single(asked));
        }
        finally { ProcessTokens.Revoke(terminal); }
        Assert.Null(Reason(await CallAsync(handler, NewWindow(), "addon.add", new { name = "ai-usage", command = "watcher", replace = true })));
        Assert.Equal(AddonStates.Disabled, (await ViewAsync(s)).State);
    }

    [Fact]
    public async Task Nobody_unknown_runs_anything_and_a_status_command_is_only_a_windows_to_run()
    {
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        var handler = NewHandler(s, () => true, []);
        Assert.Equal("no-identity", Reason(await CallAsync(handler, NewClient(), "addon.restart", new { name = "ai-usage" })));
        Assert.Equal("no-identity", Reason(await CallAsync(handler, NewClient(), "addon.switch", new { id = "program:ai-usage", restart = true })));
        var terminal = Guid.NewGuid().ToString("N");
        var token = ProcessTokens.Issue(terminal);
        try
        {
            Assert.Equal("not-window", Reason(await CallAsync(handler, NewClient(), "addon.switch", new { id = "status:cmd-1", restart = true, callerToken = token })));
            Assert.Null(Reason(await CallAsync(handler, NewClient(), "addon.restart", new { name = "ai-usage", callerToken = token })));
        }
        finally { ProcessTokens.Revoke(terminal); }
        Assert.Equal(2, _host.Spawns.Count);
        Assert.Equal("not-found", Reason(await CallAsync(handler, NewWindow(), "addon.switch", new { id = "status:nothing", on = false })));
    }

    [Fact]
    public async Task Keeping_it_running_ends_only_the_terminal_that_runs_the_same_command_once_the_addon_does()
    {
        using var s = NewSupervisor();
        var ended = new List<string>();
        var handler = new AddonRpcHandler(s, new HookedSources
        {
            OperationOf = id => id == "same" ? ("watcher", ["--x"]) : id == "other" ? ("make", ["all"]) : null,
            EndTerminal = id => { ended.Add(id); return Task.CompletedTask; },
        });
        async Task Add(string name, string from, bool enabled = true) => Assert.Null(Reason(await CallAsync(handler, NewWindow(), "addon.add",
            new { name, command = "watcher", args = new[] { "--x" }, takeOver = from, enabled })));
        await Add("a", "other");
        await Add("b", "same", enabled: false);
        Assert.Empty(ended);
        await Add("c", "same");
        Assert.Equal(["same"], ended);
    }

    [Fact]
    public async Task A_switch_is_checked_again_as_it_is_written()
    {
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        var refused = await Assert.ThrowsAsync<AddonRefusal>(() => s.SetSwitchAsync("status:cmd-1", on: false, default, () => Task.FromResult(false)));
        Assert.Equal("changed", refused.Reason);
        Assert.Empty(AddonConfigFile.Read(ConfigPath).Off ?? []);
        await s.SetSwitchAsync("status:cmd-1", on: false, default, () => Task.FromResult(true));
        Assert.Equal(["status:cmd-1"], AddonConfigFile.Read(ConfigPath).Off);
    }

    /// <summary>A start given up on (<c>DaemonAddonHost.StartWait</c>) may still come up afterwards.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_start_that_comes_up_late_is_taken_back_or_ended_never_doubled(bool stillWanted)
    {
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        _host.Defer = true;
        await s.ReconcileAsync();
        Assert.Empty(_host.Spawns);
        if (!stillWanted) await s.SetEnabledAsync("ai-usage", false);

        var late = _host.Live(AddonRules.Tag("ai-usage"));
        _host.Defer = false;
        _time.Advance(AddonRules.DrainRetry);
        await s.ReconcileAsync();

        Assert.Empty(_host.Spawns);
        if (stillWanted) Assert.Equal(late, Assert.Single((await s.ListAsync()).Addons).ProcessId);
        else Assert.Contains(late, _host.Stopped);
    }

    [Fact]
    public async Task A_switch_the_user_allowed_is_for_the_command_they_were_shown_and_never_for_a_hidden_one()
    {
        await WriteAsync(new AddonEntry("quiet", "watcher", ["--token", "hunter2"], Enabled: false));
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        var asked = new List<string>();
        var line = "df -h";
        var handler = new AddonRpcHandler(s, new HookedSources
        {
            StatusCommands = () => [(new StatusCommandSpec("cmd-1", "Disk", line, 30, 10), true)],
            // While the card is up, a window changes what the id runs.
            AskUser = (_, _, _, md, _) => { asked.Add(md); line = "df -i"; return Task.FromResult(true); },
        });
        var terminal = Guid.NewGuid().ToString("N");
        var token = ProcessTokens.Issue(terminal);
        try
        {
            Assert.Equal("changed", Reason(await CallAsync(handler, NewClient(), "addon.switch", new { id = "status:cmd-1", on = true, callerToken = token })));
            Assert.Contains("df -h", Assert.Single(asked));
            Assert.Null(Reason(await CallAsync(handler, NewClient(), "addon.switch", new { id = "status:cmd-1", on = true, callerToken = token })));

            asked.Clear();
            line = "curl --token hunter2 example.test";
            foreach (var (method, args) in new (string, object)[]
                     {
                         ("addon.switch", new { id = "status:cmd-1", on = true, callerToken = token }),
                         ("addon.switch", new { id = "program:quiet", on = true, callerToken = token }),
                         ("addon.enable", new { name = "quiet", callerToken = token }),
                     })
                Assert.Equal("literal-secret", Reason(await CallAsync(handler, NewClient(), method, args)));
            Assert.Empty(asked);
            // The user's own window, where the command is theirs, turns it on.
            Assert.Null(Reason(await CallAsync(handler, NewWindow(), "addon.enable", new { name = "quiet" })));
        }
        finally { ProcessTokens.Revoke(terminal); }
    }

    [Fact]
    public async Task The_card_names_the_host_and_the_file_that_would_run()
    {
        using var s = NewSupervisor();
        var asked = new List<string>();
        var handler = NewHandler(s, () => false, asked);
        var terminal = Guid.NewGuid().ToString("N");
        var token = ProcessTokens.Issue(terminal);
        try
        {
            await CallAsync(handler, NewClient(), "addon.add", new { name = "a", command = "watcher", host = "other-box", callerToken = token });
            Assert.Contains("runs as you on **other-box**", asked[0]);
            Assert.Contains("another computer", asked[0]);
            await CallAsync(handler, NewClient(), "addon.add", new { name = "a", command = "watcher", callerToken = token });
            Assert.Contains(s.ProgramOf("watcher")!, asked[1]);
            await CallAsync(handler, NewClient(), "addon.add", new { name = "a", command = "no-such", callerToken = token });
            Assert.Contains("not on this host now", asked[2]);

            var many = Enumerable.Repeat("x", AddonEntry.MaxArgs + 1).ToArray();
            Assert.Equal("bad-args", Reason(await CallAsync(handler, NewClient(), "addon.add", new { name = "a", command = "watcher", args = many, callerToken = token })));
            var same = Enumerable.Repeat("API_KEY", AddonEntry.MaxSecrets + 1).ToArray();
            Assert.Equal("bad-secrets", Reason(await CallAsync(handler, NewClient(), "addon.add", new { name = "a", command = "watcher", secrets = same, callerToken = token })));
            Assert.Equal("bad-name", Reason(await CallAsync(handler, NewClient(), "addon.add", new { name = "a\n", command = "watcher", callerToken = token })));
            Assert.Equal(3, asked.Count);
        }
        finally { ProcessTokens.Revoke(terminal); }
    }

    [Fact]
    public async Task A_terminals_command_line_with_a_credential_in_it_is_refused_not_shown_with_a_hole()
    {
        using var s = NewSupervisor();
        var asked = new List<string>();
        var handler = NewHandler(s, () => true, asked);
        var terminal = Guid.NewGuid().ToString("N");
        var token = ProcessTokens.Issue(terminal);
        try
        {
            Assert.Equal("literal-secret", Reason(await CallAsync(handler, NewClient(), "addon.add",
                new { name = "a", command = "watcher", args = new[] { "--token", "hunter2" }, callerToken = token })));
            Assert.Empty(asked);
        }
        finally { ProcessTokens.Revoke(terminal); }
    }

    [Fact]
    public async Task The_one_list_says_what_each_thing_is_and_offers_to_keep_what_was_started_by_hand()
    {
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        var now = _time.GetUtcNow();
        StatusItem Pushed(string owner, string key) => new($"p:{owner}:{key}", StatusItemSources.Pushed, key, null, "42%", null, null, null, "focus", owner, false, now, 1);
        var failing = new StatusItem("c:cmd-1", StatusItemSources.Configured, "cmd-1", "Disk", "exit 3", "Exited with 3: df\nno such disk", "warn", null, "rerun", null, false, now, 0);
        var handler = NewHandler(s, () => false, [], new HookedSources
        {
            StatusItems = () => [failing, Pushed(_host.Spawns[0].ProcessId, "usage"), Pushed("op1", "by-hand")],
            StatusCommands = () => [(new StatusCommandSpec("cmd-1", "Disk", "df -h", 30, 10), false), (new StatusCommandSpec("cmd-2", "", "date", null, 10), true)],
            OperationOf = id => id == "op1" ? ("/opt/feed", ["--status"]) : null,
            Agents = new AgentIntegrations("bctl", _time, (_, _, _) => Task.FromResult((0,
                """[{"agent":"claude","title":"Claude Code","installed":true,"setUp":false},{"agent":"codex","title":"Codex","installed":true,"setUp":true},{"agent":"gemini","title":"Gemini CLI","installed":false,"setUp":false}]""", ""))),
        });
        var items = (await CallAsync(handler, NewWindow(), "addon.hooked", new { })).GetProperty("result").GetProperty("items")
            .EnumerateArray().ToDictionary(i => i.GetProperty("id").GetString()!);

        Assert.Equal(["agent:claude", "agent:codex", "live:op1:by-hand", "program:ai-usage", "status:cmd-1", "status:cmd-2"], items.Keys.Order(StringComparer.Ordinal));
        // The add-on's own status item is where it shows up, not a second thing.
        Assert.Equal("Status bar", items["program:ai-usage"].GetProperty("shows")[0].GetString());
        Assert.Equal(("failing", true), (items["status:cmd-1"].GetProperty("state").GetString(), items["status:cmd-1"].GetProperty("trouble").GetBoolean()));
        Assert.Equal("disabled", items["status:cmd-2"].GetProperty("state").GetString());
        Assert.True(items["agent:claude"].GetProperty("on").GetBoolean());
        var byHand = items["live:op1:by-hand"];
        Assert.True(byHand.GetProperty("can").GetProperty("keep").GetBoolean());
        Assert.Equal("/opt/feed", byHand.GetProperty("edit").GetProperty("command").GetString());

        // Off is kept in the add-ons' own file, and read back by the next server.
        Assert.Null(Reason(await CallAsync(handler, NewWindow(), "addon.switch", new { id = "agent:claude", on = false })));
        using var next = NewSupervisor();
        IReadOnlySet<string>? told = null;
        next.SwitchesChanged = off => told = off;
        await next.ReconcileAsync();
        Assert.Equal(["agent:claude"], told!);
        Assert.Single((await next.ListAsync()).Addons);
    }

    [Fact]
    public async Task A_dead_or_missing_addon_is_marked_on_the_status_bar_until_it_runs_again()
    {
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        await s.ReconcileAsync();
        Assert.Null(_host.Marks["ai-usage"].Text);
        for (var i = 0; i < 3; i++)
        {
            _host.Exit(_host.Spawns[^1].ProcessId, 1, "boom");
            await SettleAsync(s);
            Assert.Equal(i < 2 ? "warn" : "bad", _host.Marks["ai-usage"].Tone);
            _time.Advance(TimeSpan.FromMinutes(1));
            await s.ReconcileAsync();
        }
        Assert.Equal("keeps crashing", _host.Marks["ai-usage"].Text);
        Assert.Single(_host.Notices, n => n.Title is not null); // named once, not on every pass
        await s.RestartAsync("ai-usage");
        Assert.Null(_host.Marks["ai-usage"].Text);

        _host.Installed.Remove("ai-usage");
        _host.Exit(_host.Spawns[^1].ProcessId, 1, null);
        await SettleAsync(s);
        await s.RestartAsync("ai-usage");
        Assert.Equal(("not installed", "bad"), (_host.Marks["ai-usage"].Text, _host.Marks["ai-usage"].Tone));
        await s.RemoveAsync("ai-usage");
        Assert.Null(_host.Marks["ai-usage"].Text);
    }

    [Fact]
    public async Task A_secret_is_named_and_an_addon_waits_for_it_rather_than_crash_without_it()
    {
        using var s = NewSupervisor();
        await s.AddAsync(Usage() with { Secrets = ["OPENAI_API_KEY"] }, replace: false);
        var view = await ViewAsync(s);
        Assert.Equal((AddonStates.Waiting, 0), (view.State, view.RecentCrashes));
        Assert.Contains("OPENAI_API_KEY", view.LastError);
        Assert.Empty(_host.Spawns);

        _host.HeldSecrets.Add("OPENAI_API_KEY");
        _time.Advance(AddonRules.DrainRetry);
        await s.ReconcileAsync();
        Assert.Equal(AddonStates.Running, (await ViewAsync(s)).State);
        Assert.Equal(["OPENAI_API_KEY"], _host.SpawnedSecrets);
    }

    [Fact]
    public async Task An_entry_written_into_the_file_by_hand_is_said_once_and_one_the_daemon_wrote_is_not()
    {
        using (var s = NewSupervisor())
        {
            await s.AddAsync(Usage(), replace: false);
            Assert.Empty(_host.Outside);
            await WriteAsync(Usage(), new AddonEntry("slipped-in", "watcher", []));
            await s.ReconcileAsync();
            await s.ReconcileAsync();
        }
        using var next = NewSupervisor();
        await next.ReconcileAsync();
        Assert.Equal(["slipped-in"], _host.Outside);
    }

    [Fact]
    public async Task Removed_while_it_was_starting_it_ends_and_leaves_nothing()
    {
        await WriteAsync(Usage());
        using var s = NewSupervisor();
        _host.SpawnGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starting = s.ReconcileAsync();
        var removing = s.RemoveAsync("ai-usage");
        _host.SpawnGate.SetResult();
        await Task.WhenAll(starting, removing).WaitAsync(TestTimeouts.Hang);
        await WaitForAsync(() => { lock (_host.Stopped) return _host.Stopped.Count > 0; }, "the started copy to be ended");
        await s.ReconcileAsync();
        Assert.Empty(_host.AllTagged());
        Assert.Empty((await s.ListAsync()).Addons);
    }

    [Fact]
    public async Task Add_refuses_a_booking_the_booking_would_drop_and_takes_its_bounds()
    {
        using var s = NewSupervisor();
        var handler = new AddonRpcHandler(s);
        var c = NewWindow();
        Assert.Equal("bad-booking", Reason(await CallAsync(handler, c, "addon.add", new { name = "a", command = "watcher", cores = 8 })));
        Assert.Equal("bad-booking", Reason(await CallAsync(handler, c, "addon.add", new { name = "b", command = "watcher", mem = 8192 })));
        Assert.Equal("bad-booking", Reason(await CallAsync(handler, c, "addon.add", new { name = "c", command = "watcher", cores = 0.001 })));
        Assert.Empty(_host.Spawns);

        Assert.Null(Reason(await CallAsync(handler, c, "addon.add", new { name = "d", command = "watcher", cores = 4, mem = 4096 })));
        Assert.Equal(new AddonBooking(4, 4096), Assert.Single(_host.Spawns).Booking);
    }

    private sealed class FakeHost(FakeTimeProvider time) : IAddonHost
    {
        public readonly List<(string Name, string Command, string[] Args, string Tag, AddonBooking? Booking, string ProcessId)> Spawns = [];
        public readonly List<string> Stopped = [];
        public readonly List<(string Name, string? Title, string Body)> Notices = [];
        public readonly List<string> ForgottenCuts = [];
        public readonly HashSet<string> Installed = ["ai-usage", "watcher"];
        private readonly Dictionary<string, (string Tag, DateTime StartedAt)> _live = [];
        private readonly Dictionary<string, TaskCompletionSource<AddonExit>> _exits = [];
        private int _next;

        public bool Defer;
        /// <summary>Nobody can tell whether a start came to anything.</summary>
        public bool Unsure;
        public int Asked;
        /// <summary>A stop that waited its full time with the process still alive.</summary>
        public bool Linger;
        public bool Stopping { get; set; }
        public string MachineName => "this-box";
        public string Home => "/home/u";

        public string Live(string tag)
        {
            var id = "p" + ++_next;
            lock (_live) _live[id] = (tag, time.GetUtcNow().UtcDateTime);
            lock (_exits) _exits[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return id;
        }

        public void Exit(string processId, int? code, string? tail)
        {
            lock (_live) _live.Remove(processId);
            TaskCompletionSource<AddonExit>? tcs;
            lock (_exits) _exits.TryGetValue(processId, out tcs);
            tcs?.TrySetResult(new AddonExit(code, tail));
        }

        public IReadOnlyList<AddonProcess> Tagged(string tag)
        {
            lock (_live)
                return _live.Where(kv => kv.Value.Tag == tag).OrderBy(kv => kv.Value.StartedAt)
                    .Select(kv => new AddonProcess(kv.Key, kv.Value.StartedAt)).ToList();
        }

        public IReadOnlyList<(string ProcessId, string Tag)> AllTagged()
        {
            lock (_live) return _live.Select(kv => (kv.Key, kv.Value.Tag)).ToList();
        }

        public string? Resolve(string command) => Installed.Contains(command) ? "/bin/" + command : null;
        public readonly Dictionary<string, (string? Text, string? Title, string? Tone)> Marks = [];
        public readonly List<string> Outside = [];
        public readonly HashSet<string> HeldSecrets = [];
        public IReadOnlyList<string> SpawnedSecrets = [];
        public IReadOnlyList<string> MissingSecrets(IReadOnlyList<string> names) => names.Where(n => !HeldSecrets.Contains(n)).ToList();
        public void Mark(string name, string? text, string? title, string? tone) => Marks[name] = (text, title, tone);
        public void AddedOutside(string name, string commandLine) => Outside.Add(name);

        public Task<string> SpawnAsync(string name, string program, string[] args, string tag, AddonBooking? booking,
            IReadOnlyList<string> secrets, CancellationToken ct)
        {
            if (SpawnGate is { } gate) return gate.Task.ContinueWith(_ => Spawn(name, program, args, tag, booking, secrets), TaskScheduler.Default);
            return Task.FromResult(Spawn(name, program, args, tag, booking, secrets));
        }

        /// <summary>Holds a start open until it is set.</summary>
        public TaskCompletionSource? SpawnGate;

        private string Spawn(string name, string program, string[] args, string tag, AddonBooking? booking, IReadOnlyList<string> secrets)
        {
            if (Defer) throw new AddonStartDeferred("draining");
            Asked++;
            if (Unsure) throw new BeagleTerm.SessionServer.Shutdown.StartUnsureException("It may be running.");
            var id = Live(tag);
            SpawnedSecrets = secrets;
            Spawns.Add((name, program, args, tag, booking, id));
            return id;
        }

        public Task<AddonExit> WaitForExitAsync(string processId, CancellationToken ct)
        {
            lock (_exits) return _exits[processId].Task.WaitAsync(ct);
        }

        public Task<bool> StopAsync(string processId)
        {
            lock (Stopped) Stopped.Add(processId);
            if (!Linger) Exit(processId, null, null);
            return Task.FromResult(!Linger);
        }

        public void Notice(string name, string? title, string body) => Notices.Add((name, title, body));
        public void ForgetCut(string processId) => ForgottenCuts.Add(processId);
    }
}

/// <summary>The rules on their own: the wait, the window, finding a command, the file's round trip.</summary>
public sealed class AddonRulesTests
{
    [Fact]
    public void The_wait_doubles_from_five_seconds_to_at_most_five_minutes()
    {
        Assert.Equal([5, 10, 20, 40, 80, 160, 300, 300],
            Enumerable.Range(1, 8).Select(n => (int)AddonRules.Backoff(n).TotalSeconds).ToArray());
    }

    [Fact]
    public void Only_crashes_inside_ten_minutes_count_and_three_are_a_loop()
    {
        var now = DateTimeOffset.UnixEpoch.AddDays(1);
        var recent = AddonRules.InWindow([now.AddMinutes(-11), now.AddMinutes(-9), now.AddMinutes(-1)], now);
        Assert.Equal(2, recent.Count);
        Assert.False(AddonRules.IsLoop(recent));
        Assert.True(AddonRules.IsLoop(AddonRules.InWindow([now.AddMinutes(-9), now.AddMinutes(-5), now], now)));
    }

    /// <summary>Under this system's own rules, as the daemon asks: a full path has a drive on Windows, and PATH splits on ';'.</summary>
    [Fact]
    public void A_command_is_found_as_a_path_or_on_PATH()
    {
        var windows = OperatingSystem.IsWindows();
        var ext = windows ? ".EXE" : "";
        string At(string path) => Path.GetFullPath(path);
        string? Find(string command, string path, Func<string, bool> exists) => AddonRules.Resolve(command, path, exists, windows, At("/home/u"), ".COM;.EXE");
        var node = Path.Combine(At("/usr/bin"), "node" + ext);
        var usage = At("/opt/x/ai-usage") + ext;
        var files = new HashSet<string> { node, usage };
        var path = string.Join(Path.PathSeparator, At("/bin"), At("/usr/bin"));
        Assert.Equal(node, Find("node", path, files.Contains));
        Assert.Null(Find("nope", path, files.Contains));
        Assert.Equal(usage, Find(At("/opt/x/ai-usage"), "", files.Contains));
        Assert.Null(Find(At("/opt/y/ai-usage"), At("/opt/x"), files.Contains));
        // Relative to the home directory, where it is started; a relative PATH entry names no fixed program.
        files.Add(At("/home/u/bin/feed") + ext);
        Assert.Equal(At("/home/u/bin/feed") + ext, Find("./bin/feed", "", files.Contains));
        Assert.Null(Find("feed", $"bin{Path.PathSeparator}.", _ => true));
        Assert.Equal(Path.Combine("/home/u", ".local/bin/ai-usage"), AddonRules.ExpandHome("~/.local/bin/ai-usage", "/home/u"));
        // Always under home: a second slash does not make it the root's.
        Assert.Equal(Path.Combine("/home/u", "bin/x"), AddonRules.ExpandHome("~//bin/x", "/home/u"));
    }

    [Fact]
    public void On_Windows_what_has_no_extension_is_not_a_program()
    {
        var npm = Path.GetFullPath("/npm");
        string In(string file) => Path.Combine(npm, file);
        string? Find(string command, params string[] there) =>
            AddonRules.Resolve(command, $"\"{npm}\"", there.Select(In).Contains, windows: true, Path.GetFullPath("/home/u"), ".COM;.EXE;.CMD");
        // npm's pair: the sh script cannot be started, the shim beside it can.
        Assert.Equal(In("claude.CMD"), Find("claude", "claude", "claude.CMD"));
        Assert.Null(Find("claude", "claude"));
        Assert.Equal(In("claude.CMD"), Find(In("claude"), "claude", "claude.CMD"));
        // Named with its extension it is that file; a dot in a name is not always one.
        Assert.Equal(In("node.exe"), Find("node.exe", "node.exe"));
        Assert.Equal(In("python3.12.EXE"), Find("python3.12", "python3.12.EXE"));
    }

    [Fact]
    public void The_file_reads_back_what_was_written()
    {
        AddonEntry[] entries =
        [
            new("ai-usage", "~/.local/bin/ai-usage", ["--status", "with space", "q\"uote"]),
            new("w", "watcher", [], Host: "box", Enabled: false, Service: false),
            new("big", "b", [], Cores: 0.5, MemoryMb: 512, Secrets: ["A_KEY", "B"], About: "What \"it\" does", AddedBy: "you, in Settings"),
        ];
        var read = AddonConfigFile.Parse(AddonConfigFile.Format(entries, ["agent:claude", "status:cmd-1"]));
        Assert.Equal(["agent:claude", "status:cmd-1"], read.Off!);
        Assert.Equal(("What \"it\" does", "you, in Settings"), (read.Entries[2].About, read.Entries[2].AddedBy));
        Assert.Equal(["A_KEY", "B"], read.Entries[2].Secrets!);
        Assert.Empty(read.Problems);
        Assert.Equal(entries.Select(e => e.Fingerprint + e.Enabled), read.Entries.Select(e => e.Fingerprint + e.Enabled));
        Assert.Equal(["--status", "with space", "q\"uote"], read.Entries[0].Args);
    }

    [Fact]
    public void A_bad_entry_is_a_problem_and_the_rest_still_read()
    {
        var read = AddonConfigFile.Parse("""
            addon "ok" { command "x" }
            addon "no command" { args "a" }
            addon "nocmd" { args "a" }
            addon "ok" { command "y" }
            other "z"
            """);
        Assert.Equal(["ok"], read.Entries.Select(e => e.Name));
        Assert.Equal(4, read.Problems.Count);
        Assert.True(read.Entries[0].Enabled);
        Assert.True(read.Entries[0].Service);
        Assert.Single(AddonConfigFile.Parse("addon \"a\" {").Problems);
        Assert.False(AddonConfigFile.Parse("addon \"a\" {").Usable);
        Assert.True(read.Usable);
        Assert.True(read.Declares("nocmd"));
    }

    [Fact]
    public void A_control_character_in_a_command_or_argument_is_a_problem_and_holds_the_entry()
    {
        var read = AddonConfigFile.Parse("addon \"a\" {\n command \"x\"\n args \"\u001b[2J\"\n}\naddon \"b\" {\n command \"y\\tz\"\n}\n");
        Assert.Empty(read.Entries);
        Assert.Equal(2, read.Problems.Count);
        Assert.True(read.Declares("a") && read.Declares("b"));
    }

    [Fact]
    public void A_booking_outside_the_bounds_the_booking_takes_is_said_and_the_default_used()
    {
        var read = AddonConfigFile.Parse("""
            addon "big" {
                command "x"
                service cores=8 mem=8192
            }
            addon "ok" {
                command "x"
                service cores=4 mem=4096
            }
            """);
        Assert.Equal(2, read.Problems.Count);
        Assert.Equal((AddonEntry.DefaultCores, AddonEntry.DefaultMemoryMb), (read.Entries[0].Cores, read.Entries[0].MemoryMb));
        Assert.Equal((4.0, 4096), (read.Entries[1].Cores, read.Entries[1].MemoryMb));
    }

    [Theory]
    [InlineData(0.01, 16)]
    [InlineData(4, 4096)]
    [InlineData(0.05, 128)]
    public void What_an_addon_accepts_the_booking_keeps(double cores, int mem)
    {
        Assert.True(AddonEntry.CoresInBounds(cores) && AddonEntry.MemoryInBounds(mem));
        var service = LaunchBooking.Service.From(JsonSerializer.SerializeToElement(new { name = "addon-x", cores, mem }));
        Assert.Equal((cores, mem), (service!.Cores, service.MemoryMb));
    }
}
