using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Tests.Events;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>
/// The daemon's pending-shutdown state machine, driven with a fake host and a fake clock:
/// announce, pending, when-idle, the deadline, cancel, and the one mailbox note per terminal.
/// </summary>
public sealed class ShutdownPlannerTests
{
    private sealed class FakeHost : IShutdownHost
    {
        public readonly List<ShutdownTerminal> Live = [];
        public readonly List<(string Id, string Text)> Mail = [];
        public readonly List<(string Type, object Data)> Emitted = [];
        public readonly List<(string Method, object Payload)> Notified = [];
        public readonly List<string> FinalStops = [];
        public readonly EventBus Bus = new();
        public readonly List<BeagleEvent> Events = [];

        public IReadOnlyList<ShutdownTerminal> Terminals()
        {
            var read = Live.ToList();
            if (Interlocked.Exchange(ref OnceRead, null) is { } once) once();
            return read;
        }
        /// <summary>Runs once, as the terminals have been read.</summary>
        public Action? OnceRead;
        /// <summary>When set, a note is not delivered before this completes.</summary>
        public TaskCompletionSource? HoldMail;
        public async Task<bool> MailAsync(string processId, string text, CancellationToken ct)
        {
            Mail.Add((processId, text));
            if (HoldMail is { } hold) await hold.Task.WaitAsync(ct);
            return true;
        }
        /// <summary>The terminals whose screen gets saved, and what happens while that takes its time.</summary>
        public readonly HashSet<string> Saves = [];
        public int SaveCalls;
        public Action? WhileSaving;
        public bool SavesScreens { get; set; } = true;
        public void Shell(string id, string state = "idle")
        {
            Set(id, state);
            Live[^1] = Live[^1] with { SavesText = true };
        }
        public Task<IReadOnlySet<string>> SaveScreensAsync(IReadOnlySet<string>? moved)
        {
            WhileSaving?.Invoke();
            SaveCalls++;
            return Task.FromResult<IReadOnlySet<string>>(Saves);
        }
        public void Emit(string type, object data)
        {
            Emitted.Add((type, data));
            if (Bus.Emit(type, EventSubject.None, data) is { } e) Events.Add(e);
        }
        public void NotifyClients(string method, object payload) => Notified.Add((method, payload));
        public Task FinalStopAsync(string reason, CancellationToken ct) { FinalStops.Add(reason); return Task.CompletedTask; }

        /// <summary>Its services leave when this completes, and at once when it has none; how often they were asked, and told to go on.</summary>
        public TaskCompletionSource Services = new();
        public int AskedToLeave, Stayed;
        /// <summary>A service is being started and has no terminal yet.</summary>
        public bool ServiceStarts;
        public Task LeaveServicesAsync() { AskedToLeave++; return ServiceStarts || Live.Any(t => t.Service) ? Services.Task : Task.CompletedTask; }
        public void StayServices() { Stayed++; Services = new(); }
        public void Service(string id, string state)
        {
            Set(id, state);
            Live[^1] = Live[^1] with { Service = true };
        }

        public void Set(string id, string state)
        {
            Live.RemoveAll(t => t.ProcessId == id);
            Live.Add(new ShutdownTerminal(id, "%" + id, "term-" + id, state));
        }
    }

    private static ShutdownRequest Req(string action = ShutdownPlanner.ActionStop, int graceSeconds = 30, bool whenIdle = false,
        bool immediately = false, bool untilIdle = false)
        => new(action, "test reason", TimeSpan.FromSeconds(graceSeconds), whenIdle, immediately, null, "window", untilIdle);

    private static ShutdownRequest UntilIdle() => Req(ShutdownPlanner.ActionReplace, untilIdle: true);

    private static string Json(object o) => System.Text.Json.JsonSerializer.Serialize(o);

    // ---- the announcement and the tick ---------------------------------------------------------------------

    [Fact]
    public async Task ATickDuringTheAnnouncement_LeavesTheFinalStopToTheAnnouncer_WhichRepliesFirst()
    {
        var (planner, host, _) = Make();
        host.Set("a", "idle");
        host.HoldMail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var announcing = planner.AnnounceAsync(Req(whenIdle: true));
        Assert.Single(host.Mail); // told, and the note is still on its way

        await planner.TickAsync();
        Assert.Empty(host.FinalStops);
        Assert.Equal(ShutdownPlanner.StatePending, planner.Current()!.State);

        host.HoldMail.SetResult();
        var announced = await announcing.WaitAsync(TestTimeouts.Hang);
        Assert.Empty(host.FinalStops); // handed back, not run: the caller has its reply to write
        Assert.NotNull(announced.FinalStop);
        await announced.FinalStop();
        Assert.Single(host.FinalStops);
    }

    [Fact]
    public async Task AnAnnouncementWhoseCallerWentAway_IsCarriedOnByTheTick()
    {
        var (planner, host, _) = Make();
        host.Set("a", "idle");
        host.HoldMail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gone = new CancellationTokenSource();
        var announcing = planner.AnnounceAsync(Req(whenIdle: true), gone.Token);
        gone.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => announcing.WaitAsync(TestTimeouts.Hang));

        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
    }

    // ---- the screens are saved before a replace proceeds ----------------------------------------------------

    /// <summary>Whoever replaces the server may end it on that word, so the screens are on disk by then.</summary>
    [Fact]
    public async Task AReplace_SavesTheScreens_BeforeItSaysThatItProceeds()
    {
        var (planner, host, _) = Make();
        host.Set("a", "idle");
        var saidBefore = new List<bool>();
        host.WhileSaving = () => saidBefore.Add(host.Notified.Any(n => n.Method == ShutdownPlanner.ProceedingEvent)
            || planner.Current()!.State == ShutdownPlanner.StateProceeding);

        await planner.AnnounceAsync(Req(ShutdownPlanner.ActionReplace, immediately: true));

        Assert.Equal([false], saidBefore);
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
    }

    /// <summary>Saving can take seconds: an agent that goes to work meanwhile is not cut off as idle.</summary>
    [Theory]
    [InlineData("announced")]
    [InlineData("tick")]
    [InlineData("switched")]
    public async Task AnAgentThatGoesToWorkWhileTheScreensAreSaved_IsWaitedFor(string by)
    {
        var (planner, host, _) = Make();
        host.Set("a", by == "announced" ? "idle" : "working");
        host.WhileSaving = () => host.Set("a", "working");
        if (by == "switched") await planner.AnnounceAsync(Req(ShutdownPlanner.ActionReplace));
        if (by == "switched") host.Set("a", "idle");
        await planner.AnnounceAsync(UntilIdle());
        if (by == "tick")
        {
            host.Set("a", "idle");
            await planner.TickAsync();
        }
        Assert.Equal(ShutdownPlanner.StatePending, planner.Current()!.State);

        host.WhileSaving = null;
        host.Set("a", "idle");
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
    }

    [Fact]
    public async Task ATerminalThatStartsWhileTheScreensAreSaved_IsToldAndWaitedFor()
    {
        var (planner, host, _) = Make();
        host.WhileSaving = () => host.Set("a", "working");
        await planner.AnnounceAsync(UntilIdle());
        Assert.Equal(ShutdownPlanner.StatePending, planner.Current()!.State);
        await planner.TickAsync();
        Assert.Equal("a", Assert.Single(host.Mail).Id);
    }

    [Fact]
    public async Task PreviewAndSave_SaysPerTerminalWhetherItsTextIsSaved()
    {
        var (planner, host, _) = Make();
        host.Set("a", "idle");
        host.Set("b", "idle");
        host.Saves.Add("a");

        var items = (await planner.PreviewAndSaveAsync(liveUpgrade: false)).Items.ToDictionary(i => i.Id, i => i.TextSaved);

        Assert.Equal(new Dictionary<string, bool?> { ["a"] = true, ["b"] = false }, items);
        Assert.All(planner.Preview().Items, i => Assert.Null(i.TextSaved));
        Assert.Null(planner.Current());
    }

    // ---- the question about unsaved text ---------------------------------------------------------------------

    private static ShutdownRequest Asking(bool immediately = false, bool untilIdle = false)
        => Req(ShutdownPlanner.ActionReplace, immediately: immediately, untilIdle: untilIdle) with { AskUnsaved = true };

    private static string? Asked(ShutdownPlanner planner)
        => planner.Current()!.Question is { } q ? string.Join(",", q.Shells.Select(t => t.ProcessId).Order(StringComparer.Ordinal)) : null;

    /// <summary>Whatever ends the wait, a shell whose text is not saved is asked about first, and no time that passes is an answer.</summary>
    [Theory]
    [InlineData("immediately")]
    [InlineData("deadline")]
    [InlineData("idle")]
    public async Task AReplaceThatAsks_EndsNoUnsavedShell_UntilTheUserGoesOn(string by)
    {
        var (planner, host, time) = Make();
        host.Shell("a");
        host.Shell("b");
        host.Saves.Add("b");
        await planner.AnnounceAsync(Asking(by == "immediately", by == "idle"));
        if (by == "deadline") { time.Advance(TimeSpan.FromSeconds(31)); await planner.TickAsync(); }
        Assert.Equal("a", Asked(planner));

        for (var i = 0; i < 5; i++) { time.Advance(TimeSpan.FromHours(1)); await planner.TickAsync(); }
        Assert.Equal(ShutdownPlanner.StatePending, planner.Current()!.State);
        Assert.Contains("\"unsaved\":[{\"processId\":\"a\"", Json(planner.Current()!.Wire()));

        Assert.True(await planner.GoOnWithoutAsync(planner.Current()!.Id, ["a"]));
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
    }

    [Fact]
    public async Task TheAnswer_HoldsForTheShellsNamed_AndAnotherOneIsAskedAbout()
    {
        var (planner, host, _) = Make();
        host.Shell("a");
        await planner.AnnounceAsync(Asking(immediately: true));
        var first = planner.Current()!.Question!.Number;
        host.Shell("b");

        Assert.True(await planner.GoOnWithoutAsync(planner.Current()!.Id, ["a"]));

        Assert.Equal("b", Asked(planner));
        Assert.NotEqual(first, planner.Current()!.Question!.Number);
        Assert.False(await planner.GoOnWithoutAsync("sd-other", ["b"]));
        Assert.Equal(ShutdownPlanner.StatePending, planner.Current()!.State);
    }

    [Fact]
    public async Task TextThatIsSavedAfterAll_LetsTheReplaceGoOnWithoutAnAnswer()
    {
        var (planner, host, time) = Make();
        host.Shell("a");
        await planner.AnnounceAsync(Asking(immediately: true));
        host.Saves.Add("a");
        await planner.TickAsync();
        Assert.Equal("a", Asked(planner)); // not at every tick: one try can take ten seconds

        time.Advance(ShutdownPlanner.SaveAgainEvery);
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
        Assert.False(await planner.GoOnWithoutAsync(planner.Current()!.Id, ["a"]));
    }

    [Theory]
    [InlineData("not asked for")]
    [InlineData("switched off")]
    [InlineData("an agent")]
    [InlineData("a command")]
    [InlineData("saved")]
    public async Task NoQuestion(string why)
    {
        var (planner, host, _) = Make();
        if (why == "a command") host.Set("a", "idle"); else host.Shell("a");
        if (why == "an agent") host.Live[0] = host.Live[0] with { Agent = "claude" };
        if (why == "saved") host.Saves.Add("a");
        host.SavesScreens = why != "switched off";
        await planner.AnnounceAsync(Asking(immediately: true) with { AskUnsaved = why != "not asked for" });
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
    }

    /// <summary>The answer can take all night: meanwhile work goes on, and once it is there the plan waits for idle again.</summary>
    [Fact]
    public async Task WhileItAsks_NothingIsHeld_AndAnAnswerCutsNoWorkOff()
    {
        var (planner, host, _) = Make();
        host.Shell("a");
        host.Set("b", "idle");
        await planner.AnnounceAsync(Asking(untilIdle: true));
        Assert.Null(planner.Draining());
        Assert.False(planner.HoldsQueues);

        host.Set("b", "working");
        Assert.True(await planner.GoOnWithoutAsync(planner.Current()!.Id, ["a"]));
        Assert.Equal(ShutdownPlanner.StatePending, planner.Current()!.State);
        Assert.Null(Asked(planner));
        Assert.True(planner.HoldsQueues);

        host.Set("b", "idle");
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
    }

    [Fact]
    public async Task APlanThatAsks_CanBeCancelled_AndSwitchedToIdle()
    {
        var (planner, host, _) = Make();
        host.Shell("a");
        host.Set("b", "working");
        await planner.AnnounceAsync(Asking(immediately: true));
        await planner.AnnounceAsync(UntilIdle());
        Assert.Null(Asked(planner));
        host.Set("b", "idle");
        await planner.TickAsync();
        Assert.Equal("a", Asked(planner));

        Assert.True(planner.Cancel(null, "window", null).Cancelled);
        Assert.Null(planner.Current());
    }

    /// <summary>A try to save takes seconds. What ended the wait before the user chose "when idle" does not end the new one.</summary>
    [Fact]
    public async Task ChoosingToWaitForIdle_WhileATryToSaveRuns_IsKept()
    {
        var (planner, host, time) = Make();
        host.Shell("a");
        host.Set("b", "working");
        await planner.AnnounceAsync(Asking(immediately: true));
        host.WhileSaving = () =>
        {
            host.WhileSaving = null;
            host.Saves.Add("a");
            Assert.True(planner.AnnounceAsync(UntilIdle()).IsCompletedSuccessfully);
        };
        time.Advance(ShutdownPlanner.SaveAgainEvery);
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StatePending, planner.Current()!.State);
        Assert.Null(Asked(planner));
    }

    /// <summary>Nobody would replace the server, so nobody is asked. A plan that waits for idle is taken up by the next connection.</summary>
    [Theory]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, false, true)] // this computer's own server: no later connection takes it up
    [InlineData(false, false, false, false)]
    public async Task APlanThatAsks_EndsWithTheWindowThatWantedIt(bool asks, bool untilIdle, bool resumes, bool ends)
    {
        var (planner, host, _) = Make();
        host.Shell("a", "working");
        var gone = false;
        await planner.AnnounceAsync(Asking(untilIdle: untilIdle) with { AskUnsaved = asks, RequesterGone = () => gone, Resumes = resumes });
        await planner.TickAsync();
        Assert.NotNull(planner.Current());
        gone = true;
        await planner.TickAsync();
        Assert.Equal(ends, planner.Current() is null);
    }

    /// <summary>"Replace now" on a plan that asks and waited for idle: from then on a yes ends working agents, and the question says so.</summary>
    [Fact]
    public async Task ReplaceNow_WhileItAsks_AsksAgain_ThatWorkEndsToo()
    {
        var (planner, host, _) = Make();
        host.Shell("a");
        await planner.AnnounceAsync(Asking(untilIdle: true));
        Assert.Contains("\"cutsWork\":false", Json(planner.Current()!.Wire()));
        await planner.AnnounceAsync(Asking(immediately: true));
        Assert.Equal("a", Asked(planner));
        Assert.Contains("\"cutsWork\":true", Json(planner.Current()!.Wire()));
    }

    [Fact]
    public async Task AShellOpenedWhileTheOthersAreSaved_IsSavedToo_NotAskedAbout()
    {
        var (planner, host, _) = Make();
        host.Shell("a");
        host.Saves.Add("a");
        host.WhileSaving = () =>
        {
            if (host.Live.Any(t => t.ProcessId == "b")) host.Saves.Add("b"); else host.Shell("b");
        };
        await planner.AnnounceAsync(Asking(immediately: true));
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
    }

    // ---- the dry run --------------------------------------------------------------------------------------

    [Fact]
    public async Task Preview_SaysWhatWouldStop_BusyFirst_WithCounts_AndAnnouncesNothing()
    {
        var (planner, host, _) = Make();
        host.Live.Add(new ShutdownTerminal("a", "%1", "bash", "idle", "~"));
        host.Live.Add(new ShutdownTerminal("b", "%2", "codex", "needs-input", "~/work/x"));
        host.Live.Add(new ShutdownTerminal("c", "%3", "claude", "working", "~/work/core/agnt"));
        host.Live.Add(new ShutdownTerminal("d", null, "top", "unknown"));

        var preview = planner.Preview();

        Assert.Equal(4, preview.Total);
        Assert.Equal(1, preview.Working);
        Assert.Equal(1, preview.NeedsInput);
        Assert.Equal(1, preview.Idle);
        Assert.False(preview.Quiet);
        Assert.Equal(["c", "b"], preview.Terminals.Take(2).Select(t => t.ProcessId));
        Assert.Null(preview.Plan);
        var wire = Json(preview.Wire());
        Assert.Contains("\"cwd\":\"~/work/core/agnt\"", wire);
        Assert.Contains("\"other\":1", wire);
        // A dry run: nobody was told anything.
        Assert.Empty(host.Mail);
        Assert.Empty(host.Emitted);
        Assert.Empty(host.Notified);

        await planner.AnnounceAsync(UntilIdle());
        Assert.NotNull(planner.Preview().Plan);
    }

    [Fact]
    public void Preview_OfAnEmptyHost_IsQuiet()
    {
        var (planner, _, _) = Make();
        var preview = planner.Preview();
        Assert.Equal(0, preview.Total);
        Assert.True(preview.Quiet);
    }

    // ---- replace when idle (until-idle: no deadline) ------------------------------------------------------

    [Fact]
    public async Task UntilIdle_HasNoDeadline_AndFiresWhenTheLastWorkingTerminalGoesIdle()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        host.Set("b", "working");
        host.Set("c", "idle");
        var r = await planner.AnnounceAsync(UntilIdle());

        Assert.Equal(ShutdownPlanner.StatePending, r.Plan.State);
        Assert.True(r.Plan.UntilIdle);
        var wire = Json(r.Plan.Wire());
        Assert.Contains("\"untilIdle\":true", wire);
        // No deadline at all (null here; the daemon's wire omits nulls), never a countdown to read.
        Assert.Contains("\"remainingMs\":null", wire);
        Assert.Contains("\"deadline\":null", wire);
        Assert.All(host.Mail, m => Assert.Contains("no deadline", m.Text));

        // Far past any grace, even the longest: still waiting for the agents.
        time.Advance(ShutdownPlanner.MaxGrace + TimeSpan.FromHours(3));
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StatePending, planner.Current()!.State);

        host.Set("a", "idle");
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StatePending, planner.Current()!.State);

        host.Set("b", "idle");
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
        Assert.Contains("\"trigger\":\"idle\"", Json(host.Emitted.Single(e => e.Type == ShutdownPlanner.ProceedingEvent).Data));
        // A replace is the replacer's act: the daemon never stops itself for one.
        Assert.Empty(host.FinalStops);
    }

    [Fact]
    public async Task UntilIdle_NeverFiresWhileATerminalNeedsInput()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        host.Set("b", "needs-input");
        await planner.AnnounceAsync(UntilIdle());

        host.Set("a", "idle");
        for (var i = 0; i < 10; i++)
        {
            time.Advance(TimeSpan.FromMinutes(30));
            await planner.TickAsync();
        }
        Assert.Equal(ShutdownPlanner.StatePending, planner.Current()!.State);
        Assert.DoesNotContain(host.Emitted, e => e.Type == ShutdownPlanner.ProceedingEvent);
        Assert.Equal(1, planner.Current()!.NeedsInput);

        // The user answered; the agent went idle.
        host.Set("b", "idle");
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
    }

    [Fact]
    public async Task UntilIdle_CancelsCleanly_AndNothingProceedsAfter()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        var r = await planner.AnnounceAsync(UntilIdle());

        var cancelled = planner.Cancel(r.Plan.Id, "window", "kept the older server");
        Assert.True(cancelled.Cancelled);
        Assert.Null(planner.Current());
        Assert.Contains(host.Notified, n => n.Method == ShutdownPlanner.CancelledEvent);

        host.Set("a", "idle");
        time.Advance(TimeSpan.FromHours(2));
        await planner.TickAsync();
        Assert.DoesNotContain(host.Emitted, e => e.Type == ShutdownPlanner.ProceedingEvent);
    }

    [Fact]
    public async Task UntilIdle_OnAHostWithNothingBusy_ProceedsInsideTheAnnounce()
    {
        var (planner, host, _) = Make();
        var empty = await planner.AnnounceAsync(UntilIdle());
        Assert.Equal(ShutdownPlanner.StateProceeding, empty.Plan.State);

        var (planner2, host2, _) = Make();
        host2.Set("a", "idle");
        var quiet = await planner2.AnnounceAsync(UntilIdle());
        Assert.Equal(ShutdownPlanner.StateProceeding, quiet.Plan.State);
        Assert.Empty(host.FinalStops);
    }

    [Fact]
    public async Task UntilIdle_ReplaceNowStillProceedsAtOnce()
    {
        var (planner, host, _) = Make();
        host.Set("a", "working");
        await planner.AnnounceAsync(UntilIdle());

        var now = await planner.AnnounceAsync(Req(ShutdownPlanner.ActionReplace, immediately: true));
        Assert.True(now.AlreadyPending);
        Assert.Equal(ShutdownPlanner.StateProceeding, now.Plan.State);
    }

    [Fact]
    public async Task SwitchingAGracePlanToUntilIdle_LiftsItsDeadline_AndTellsTheTerminals()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        await planner.AnnounceAsync(Req(ShutdownPlanner.ActionReplace, graceSeconds: 30));
        Assert.Single(host.Mail);

        var switched = await planner.AnnounceAsync(UntilIdle());
        Assert.True(switched.AlreadyPending);
        Assert.True(switched.Plan.UntilIdle);
        Assert.Equal(2, host.Mail.Count);
        Assert.Contains("no deadline", host.Mail[1].Text);

        time.Advance(TimeSpan.FromMinutes(10));
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StatePending, planner.Current()!.State);
    }

    [Theory]
    [InlineData("/home/u/work/agnt", "/home/u", "~/work/agnt")]
    [InlineData("/home/u", "/home/u", "~")]
    [InlineData("/home/uu/x", "/home/u", "/home/uu/x")]
    [InlineData("/srv/x", "/home/u/", "/srv/x")]
    [InlineData(null, "/home/u", null)]
    public void Cwd_IsShownWithTheHostsHomeAsTilde(string? path, string home, string? expected)
        => Assert.Equal(expected, DaemonShutdownHost.Tilde(path, home));

    private static (ShutdownPlanner Planner, FakeHost Host, FakeTimeProvider Time) Make()
    {
        var host = new FakeHost();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        return (new ShutdownPlanner(host, time, startTimer: false), host, time);
    }

    [Fact]
    public async Task Announce_StartsAPendingPlan_MailsEveryTerminalOnce_AndTellsTheStreamAndTheClients()
    {
        var (planner, host, _) = Make();
        host.Set("a", "working");
        host.Set("b", "idle");

        var r = await planner.AnnounceAsync(Req(ShutdownPlanner.ActionReplace));

        Assert.False(r.AlreadyPending);
        Assert.Equal(ShutdownPlanner.StatePending, r.Plan.State);
        Assert.Equal(1, r.Plan.Working);
        Assert.Equal(["a", "b"], host.Mail.Select(m => m.Id).Order());
        Assert.All(host.Mail, m => Assert.Contains("[beagleterm shutdown]", m.Text));
        Assert.Contains(host.Emitted, e => e.Type == ShutdownPlanner.PendingEvent);
        Assert.Contains(host.Notified, n => n.Method == ShutdownPlanner.PendingEvent);
        Assert.Empty(host.FinalStops);

        // A second announce joins the plan and tells nobody again.
        var again = await planner.AnnounceAsync(Req(ShutdownPlanner.ActionReplace));
        Assert.True(again.AlreadyPending);
        Assert.Equal(r.Plan.Id, again.Plan.Id);
        Assert.Equal(2, host.Mail.Count);
        Assert.Single(host.Emitted, e => e.Type == ShutdownPlanner.PendingEvent);
    }

    [Fact]
    public async Task ATerminalThatAppearsLater_IsToldOnTheNextTick_Once()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        await planner.AnnounceAsync(Req());
        host.Set("late", "working");

        time.Advance(TimeSpan.FromSeconds(1));
        await planner.TickAsync();
        await planner.TickAsync();

        Assert.Single(host.Mail, m => m.Id == "late");
        Assert.Single(host.Mail, m => m.Id == "a");
    }

    [Fact]
    public async Task AStop_ProceedsAtTheDeadline_AndRunsItsFinalStepAfterTheDeadlineOnly()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        await planner.AnnounceAsync(Req(graceSeconds: 30));

        time.Advance(TimeSpan.FromSeconds(29));
        await planner.TickAsync();
        Assert.Empty(host.FinalStops);

        time.Advance(TimeSpan.FromSeconds(2));
        await planner.TickAsync();
        Assert.Equal(["test reason"], host.FinalStops);
        var proceeding = host.Emitted.Single(e => e.Type == ShutdownPlanner.ProceedingEvent);
        Assert.Contains("deadline", System.Text.Json.JsonSerializer.Serialize(proceeding.Data));
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
    }

    [Fact]
    public async Task WhenIdle_ProceedsAsSoonAsNothingIsWorking_AndNeedsInputCountsAsReady()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        host.Set("b", "idle");
        await planner.AnnounceAsync(Req(whenIdle: true));

        time.Advance(TimeSpan.FromSeconds(5));
        await planner.TickAsync();
        Assert.Empty(host.FinalStops);

        host.Set("a", "needs-input");
        await planner.TickAsync();
        Assert.Single(host.FinalStops);
    }

    [Fact]
    public async Task WhenIdle_StillGivesUpAtTheDeadline()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        await planner.AnnounceAsync(Req(graceSeconds: 10, whenIdle: true));

        time.Advance(TimeSpan.FromSeconds(11));
        await planner.TickAsync();
        Assert.Single(host.FinalStops);
    }

    [Fact]
    public async Task JoiningAPendingPlanWithWhenIdle_SwitchesIt_AndImmediatelyProceedsNow()
    {
        var (planner, host, _) = Make();
        host.Set("a", "working");
        var first = await planner.AnnounceAsync(Req());
        Assert.False(first.Plan.WhenIdle);

        var switched = await planner.AnnounceAsync(Req(whenIdle: true));
        Assert.True(switched.AlreadyPending);
        Assert.True(switched.Plan.WhenIdle);
        Assert.Empty(host.FinalStops);

        var now = await planner.AnnounceAsync(Req(immediately: true));
        Assert.NotNull(now.FinalStop);
        await now.FinalStop!();
        Assert.Single(host.FinalStops);
    }

    [Fact]
    public async Task Cancel_EndsAPendingPlan_AndSaysSoOnTheStream_AndNothingProceedsAfter()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        var r = await planner.AnnounceAsync(Req());

        var wrong = planner.Cancel("sd-other", "window", null);
        Assert.False(wrong.Cancelled);
        Assert.Equal("other-plan", wrong.Why);

        var cancelled = planner.Cancel(r.Plan.Id, "window", "changed my mind");
        Assert.True(cancelled.Cancelled);
        Assert.Contains(host.Emitted, e => e.Type == ShutdownPlanner.CancelledEvent);
        Assert.Contains(host.Notified, n => n.Method == ShutdownPlanner.CancelledEvent);
        Assert.Null(planner.Current());

        time.Advance(TimeSpan.FromMinutes(5));
        await planner.TickAsync();
        Assert.Empty(host.FinalStops);
        Assert.False(planner.Cancel(null, "window", null).Cancelled);
    }

    /// <summary>A tick that is telling a late terminal has already looked at the plan and the terminals: both can change meanwhile.</summary>
    [Fact]
    public async Task ACancelWhileTheTickTellsALateTerminal_IsKept()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        await planner.AnnounceAsync(Req(graceSeconds: 30));
        host.Set("late", "working");
        time.Advance(TimeSpan.FromSeconds(31));
        host.HoldMail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tick = planner.TickAsync();
        Assert.Contains(host.Mail, m => m.Id == "late"); // being told

        Assert.True(planner.Cancel(null, "window", "changed my mind").Cancelled);
        host.HoldMail.SetResult();
        await tick.WaitAsync(TestTimeouts.Hang);

        Assert.Empty(host.FinalStops);
        Assert.DoesNotContain(host.Emitted, e => e.Type == ShutdownPlanner.ProceedingEvent);
        Assert.Equal(ShutdownPlanner.CancelledEvent, host.Notified[^1].Method); // and nothing shows it as pending again
    }

    /// <summary>The tick looks at the plan, reads the terminals and says how it stands: a cancel in between is the last word.</summary>
    [Fact]
    public async Task ACancelWhileTheTickReadsTheTerminals_IsTheLastThingSaid()
    {
        var (planner, host, _) = Make();
        host.Set("a", "working");
        await planner.AnnounceAsync(Req(graceSeconds: 30));
        host.Set("a", "needs-input"); // a change the tick has to tell
        host.OnceRead = () => Assert.True(planner.Cancel(null, "window", null).Cancelled);
        await planner.TickAsync().WaitAsync(TestTimeouts.Hang);
        Assert.Equal(ShutdownPlanner.CancelledEvent, host.Notified[^1].Method);
    }

    [Fact]
    public async Task ACancelBeforeThePlanIsAnnounced_IsTheLastThingSaid()
    {
        var (planner, host, _) = Make();
        host.Set("a", "working");
        host.OnceRead = () => Assert.True(planner.Cancel(null, "window", null).Cancelled);
        Assert.Null((await planner.AnnounceAsync(Req(graceSeconds: 30)).WaitAsync(TestTimeouts.Hang)).FinalStop);
        Assert.Equal(ShutdownPlanner.CancelledEvent, Assert.Single(host.Notified).Method);
        Assert.Empty(host.Mail);
    }

    [Fact]
    public async Task ACancelWhileTheAnnouncementIsMade_IsKept()
    {
        var (planner, host, _) = Make();
        host.Set("a", "idle");
        host.HoldMail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var announcing = planner.AnnounceAsync(Req(whenIdle: true));
        Assert.True(planner.Cancel(null, "window", null).Cancelled);
        host.HoldMail.SetResult();
        Assert.Null((await announcing.WaitAsync(TestTimeouts.Hang)).FinalStop);
        Assert.DoesNotContain(host.Emitted, e => e.Type == ShutdownPlanner.ProceedingEvent);
    }

    [Fact]
    public async Task AnAgentThatStartsWorkWhileTheTickTellsALateTerminal_IsWaitedFor()
    {
        var (planner, host, _) = Make();
        host.Set("a", "working");
        await planner.AnnounceAsync(Req(whenIdle: true));
        host.Set("a", "idle");
        host.Set("late", "idle");
        host.HoldMail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tick = planner.TickAsync();
        Assert.Contains(host.Mail, m => m.Id == "late");

        host.Set("a", "working");
        host.HoldMail.SetResult();
        await tick.WaitAsync(TestTimeouts.Hang);
        Assert.Empty(host.FinalStops);

        host.Set("a", "idle");
        await planner.TickAsync();
        Assert.Single(host.FinalStops);
    }

    [Fact]
    public async Task ADeadlineLiftedWhileTheTickTellsALateTerminal_StopsNothing()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        await planner.AnnounceAsync(Req(graceSeconds: 30));
        host.Set("late", "working");
        time.Advance(TimeSpan.FromSeconds(31));
        host.HoldMail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tick = planner.TickAsync();
        var lifting = planner.AnnounceAsync(Req(untilIdle: true));
        host.HoldMail.SetResult();
        await tick.WaitAsync(TestTimeouts.Hang);
        await lifting.WaitAsync(TestTimeouts.Hang);
        Assert.Empty(host.FinalStops);
        Assert.True(planner.Current()!.UntilIdle);
    }

    [Fact]
    public async Task AProceedingPlan_CannotBeCancelled_AndExpiresIfNothingEndsIt()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        await planner.AnnounceAsync(Req(ShutdownPlanner.ActionReplace, graceSeconds: 0));

        // A replace is released to the replacer: no final step of the daemon's own.
        Assert.Empty(host.FinalStops);
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
        Assert.Equal("proceeding", planner.Cancel(null, "window", null).Why);

        time.Advance(ShutdownPlanner.ProceedingHold + TimeSpan.FromSeconds(1));
        await planner.TickAsync();
        Assert.Null(planner.Current());
        Assert.Contains(host.Emitted, e => e.Type == ShutdownPlanner.CancelledEvent);
    }

    [Fact]
    public async Task NothingToWarn_ProceedsInsideTheAnnounce()
    {
        var (planner, host, _) = Make();
        var r = await planner.AnnounceAsync(Req());
        Assert.NotNull(r.FinalStop);
        Assert.Equal(ShutdownPlanner.StateProceeding, r.Plan.State);
        Assert.Empty(host.Mail);
    }

    [Fact]
    public async Task EveryEventItEmits_ValidatesAgainstTheSchemaFixture()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        host.Set("b", "needs-input");
        var first = await planner.AnnounceAsync(Req(ShutdownPlanner.ActionReplace));
        planner.Cancel(first.Plan.Id, "window", "no");
        await planner.AnnounceAsync(Req(graceSeconds: 5));
        time.Advance(TimeSpan.FromSeconds(6));
        await planner.TickAsync();

        var types = host.Events.Select(e => e.Type).ToHashSet();
        Assert.Contains(ShutdownPlanner.PendingEvent, types);
        Assert.Contains(ShutdownPlanner.CancelledEvent, types);
        Assert.Contains(ShutdownPlanner.ProceedingEvent, types);
        foreach (var e in host.Events)
            Assert.Empty(EventSchemaTests.ErrorsOf(EventSchemaTests.OnTheWire(e)));
    }

    [Fact]
    public void TheReasonIsOneBoundedLine()
    {
        Assert.Equal("a b", ShutdownPlanner.Clean("a\nb"));
        Assert.Equal(ShutdownPlanner.MaxReasonChars, ShutdownPlanner.Clean(new string('x', 5000)).Length);
        Assert.Equal("shutdown requested", ShutdownPlanner.Clean("  "));
    }

    // ---- services ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData("working")]
    [InlineData("needs-input")]
    public async Task An_until_idle_plan_does_not_wait_for_a_service_to_be_idle_but_for_it_to_leave(string says)
    {
        var (host, time) = (new FakeHost(), new FakeTimeProvider());
        using var planner = new ShutdownPlanner(host, time, startTimer: false);
        host.Service("s", says);
        await planner.AnnounceAsync(Req(untilIdle: true));
        Assert.Equal(1, host.AskedToLeave);
        Assert.Empty(host.Mail);
        await planner.TickAsync();
        Assert.Empty(host.FinalStops);
        host.Services.SetResult();
        await planner.TickAsync();
        Assert.Single(host.FinalStops);
        Assert.Equal((1, 0), (host.AskedToLeave, host.Stayed));
    }

    [Fact]
    public async Task Services_are_asked_in_time_for_the_deadline_and_do_not_move_it()
    {
        var (host, time) = (new FakeHost(), new FakeTimeProvider());
        using var planner = new ShutdownPlanner(host, time, startTimer: false);
        host.Service("s", "idle");
        host.Set("a", "working");
        await planner.AnnounceAsync(Req(graceSeconds: 30, whenIdle: true));
        await planner.TickAsync();
        Assert.Equal(0, host.AskedToLeave);
        time.Advance(TimeSpan.FromSeconds(30) - ShutdownPlanner.ServicesLeave);
        await planner.TickAsync();
        Assert.Equal(1, host.AskedToLeave);
        Assert.Empty(host.FinalStops);
        time.Advance(ShutdownPlanner.ServicesLeave);
        await planner.TickAsync(); // they never left
        Assert.Single(host.FinalStops);
    }

    [Fact]
    public async Task Services_run_again_when_the_plan_is_cancelled_or_waits_for_work_again()
    {
        var (host, time) = (new FakeHost(), new FakeTimeProvider());
        using var planner = new ShutdownPlanner(host, time, startTimer: false);
        host.Service("s", "idle");
        host.Set("a", "idle");
        var plan = (await planner.AnnounceAsync(Req(untilIdle: true))).Plan;
        host.Set("a", "working");
        await planner.TickAsync();
        Assert.Equal((1, 1), (host.AskedToLeave, host.Stayed));
        Assert.NotNull(planner.Draining()); // so they must be startable while it drains
        host.Set("a", "idle");
        await planner.TickAsync();
        Assert.Equal((2, 1), (host.AskedToLeave, host.Stayed));
        Assert.True(planner.Cancel(plan.Id, "window", null).Cancelled);
        Assert.Equal(2, host.Stayed);
        Assert.Empty(host.FinalStops);
    }

    [Fact]
    public async Task The_texts_are_not_saved_again_on_every_tick_while_services_leave()
    {
        var (host, time) = (new FakeHost(), new FakeTimeProvider());
        using var planner = new ShutdownPlanner(host, time, startTimer: false);
        host.Service("s", "idle");
        await planner.AnnounceAsync(UntilIdle());
        var saves = host.SaveCalls;
        for (var i = 0; i < 5; i++) await planner.TickAsync();
        Assert.Equal((1, saves), (host.AskedToLeave, host.SaveCalls));
    }

    [Fact]
    public async Task A_stop_with_nothing_running_waits_only_for_a_service_that_was_just_starting()
    {
        var (host, time) = (new FakeHost(), new FakeTimeProvider());
        using var planner = new ShutdownPlanner(host, time, startTimer: false);
        host.ServiceStarts = true;
        await planner.AnnounceAsync(Req(graceSeconds: 600));
        await planner.TickAsync();
        host.Service("s", "idle"); // it came, and was asked
        await planner.TickAsync();
        Assert.Equal((1, 0, 0), (host.AskedToLeave, host.Stayed, host.FinalStops.Count));
        host.Services.SetResult();
        await planner.TickAsync();
        Assert.Single(host.FinalStops);
        Assert.Equal(0, host.Stayed);
    }

    [Fact]
    public async Task A_second_ask_starts_no_service_again_under_a_plan_that_proceeds()
    {
        var (host, time) = (new FakeHost(), new FakeTimeProvider());
        using var planner = new ShutdownPlanner(host, time, startTimer: false);
        host.Service("s", "idle");
        await planner.AnnounceAsync(UntilIdle());
        host.Services.SetResult();
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
        await planner.AnnounceAsync(Req(ShutdownPlanner.ActionReplace, immediately: true));
        await planner.TickAsync();
        Assert.Equal((1, 0), (host.AskedToLeave, host.Stayed));
    }

    [Fact]
    public async Task An_immediate_stop_does_not_wait_for_services()
    {
        var host = new FakeHost();
        using var planner = new ShutdownPlanner(host, new FakeTimeProvider(), startTimer: false);
        host.Service("s", "idle");
        var announced = await planner.AnnounceAsync(Req(immediately: true));
        Assert.NotNull(announced.FinalStop);
        Assert.Equal(0, host.AskedToLeave);
    }
}
