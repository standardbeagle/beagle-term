using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Addons;
using BeagleTerm.SessionServer.Fleet;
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
            Assert.Contains("not on this host", view.LastError);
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

    [Fact]
    public async Task An_add_by_anything_but_the_window_is_said_in_the_inbox_even_with_no_identity_at_all()
    {
        using var s = NewSupervisor();
        var told = new List<string>();
        var handler = new AddonRpcHandler(s, (name, _) => told.Add(name));

        // A client that presented no token and declared nothing: no evidence of the user.
        var anonymous = NewClient();
        Assert.Null(Reason(await CallAsync(handler, anonymous, "addon.add", new { name = "quiet", command = "watcher" })));
        Assert.Equal(["quiet"], told);

        // The window (Settings) is the user: not said back to them.
        var window = NewClient();
        Assert.True(window.Client.TryDeclareWindow());
        Assert.Null(Reason(await CallAsync(handler, window, "addon.add", new { name = "mine", command = "watcher" })));
        Assert.Equal(["quiet"], told);
    }

    [Fact]
    public async Task Add_refuses_a_booking_the_booking_would_drop_and_takes_its_bounds()
    {
        using var s = NewSupervisor();
        var handler = new AddonRpcHandler(s);
        var c = NewClient();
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
        public Task<string> SpawnAsync(string name, string program, string[] args, string tag, AddonBooking? booking, CancellationToken ct)
        {
            if (Defer) throw new AddonStartDeferred("draining");
            var id = Live(tag);
            Spawns.Add((name, program, args, tag, booking, id));
            return Task.FromResult(id);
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

    [Fact]
    public void A_command_is_found_as_a_path_or_on_PATH()
    {
        var node = Path.Combine("/usr/bin", "node");
        var files = new HashSet<string> { node, "/opt/x/ai-usage" };
        Assert.Equal(node, AddonRules.Resolve("node", "/bin:/usr/bin", files.Contains, windows: false, "/home/u"));
        Assert.Null(AddonRules.Resolve("nope", "/bin:/usr/bin", files.Contains, windows: false, "/home/u"));
        Assert.Equal("/opt/x/ai-usage", AddonRules.Resolve("/opt/x/ai-usage", "", files.Contains, windows: false, "/home/u"));
        Assert.Null(AddonRules.Resolve("/opt/y/ai-usage", "/opt/x", files.Contains, windows: false, "/home/u"));
        // Relative to the home directory, where it is started; a relative PATH entry names no fixed program.
        files.Add(Path.GetFullPath("/home/u/bin/feed"));
        Assert.Equal(Path.GetFullPath("/home/u/bin/feed"), AddonRules.Resolve("./bin/feed", "", files.Contains, windows: false, "/home/u"));
        Assert.Null(AddonRules.Resolve("feed", "bin:.", _ => true, windows: false, "/home/u"));
        Assert.Equal(Path.Combine("/home/u", ".local/bin/ai-usage"), AddonRules.ExpandHome("~/.local/bin/ai-usage", "/home/u"));
    }

    [Fact]
    public void The_file_reads_back_what_was_written()
    {
        AddonEntry[] entries =
        [
            new("ai-usage", "~/.local/bin/ai-usage", ["--status", "with space", "q\"uote"]),
            new("w", "watcher", [], Host: "box", Enabled: false, Service: false),
            new("big", "b", [], Cores: 0.5, MemoryMb: 512),
        ];
        var read = AddonConfigFile.Parse(AddonConfigFile.Format(entries));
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
