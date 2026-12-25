using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Shutdown;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>
/// A replace that will be a live upgrade (docs/design/live-upgrade.md) is decided by the daemon alone
/// (<see cref="LiveUpgradeReadiness"/>): the terminals it hands over keep running, so the plan neither waits for them,
/// nor drains new work, nor tells them to park; the preview lists only what is cut off. Without the daemon's yes — or
/// when the requester will not try live — every word and wait is the full stop's, as before.
/// </summary>
public sealed class ShutdownLiveUpgradeTests
{
    private sealed class Host : IShutdownHost
    {
        public readonly List<ShutdownTerminal> Live = [];
        public readonly List<(string Id, string Text)> Mail = [];
        public readonly List<LedgerTerminal> Other = [];
        public LiveUpgradeReadiness Readiness = LiveUpgradeReadiness.Unavailable("not asked");

        public IReadOnlyList<ShutdownTerminal> Terminals() => Live.ToList();
        public Task<bool> MailAsync(string processId, string text, CancellationToken ct) { Mail.Add((processId, text)); return Task.FromResult(true); }
        public void Emit(string type, object data) { }
        public void NotifyClients(string method, object payload) { }
        public Task FinalStopAsync(string reason, CancellationToken ct) => Task.CompletedTask;
        public IReadOnlyList<LedgerTerminal> OtherWork() => Other.ToList();
        public LiveUpgradeReadiness LiveUpgrade() => Readiness;
        public (string Key, string Name)? ProjectOf(string folder) => folder.StartsWith("/work/", StringComparison.Ordinal) ? ("repo:" + folder, folder[6..]) : null;

        public void Set(string id, string state)
        {
            Live.RemoveAll(t => t.ProcessId == id);
            Live.Add(new ShutdownTerminal(id, null, "term-" + id, state));
        }

        /// <summary>The daemon can upgrade live, handing over <paramref name="moving"/>.</summary>
        public void CanMove(params string[] moving)
            => Readiness = new LiveUpgradeReadiness(true, null, new HashSet<string>(moving, StringComparer.Ordinal), Shells: 2);
    }

    private static (ShutdownPlanner Planner, Host Host) Make()
    {
        var host = new Host();
        return (new ShutdownPlanner(host, new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)), startTimer: false), host);
    }

    private static ShutdownRequest Replace(bool live, bool untilIdle = true)
        => new(ShutdownPlanner.ActionReplace, "replaced by a newer build", TimeSpan.FromSeconds(30), false, false, null, "window",
            UntilIdle: untilIdle, LiveUpgrade: live);

    private static string Json(object o) => System.Text.Json.JsonSerializer.Serialize(o);

    /// <summary>
    /// A live upgrade that was refused after the go-ahead does not come: whoever announced it says so, naming its plan, and the chats'
    /// queues go on at once. Nobody else ends one that proceeds, and a stop or a restart is under way for good.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AProceedingLiveUpgrade_EndsWhenItsOwnerSaysItDoesNotCome(bool live)
    {
        var (planner, host) = Make();
        host.CanMove();
        var plan = (await planner.AnnounceAsync(Replace(live))).Plan;
        Assert.Equal(ShutdownPlanner.StateProceeding, plan.State);

        Assert.Equal("proceeding", planner.Cancel(plan.Id, "window", null).Why);
        Assert.Equal("proceeding", planner.Cancel(null, "window", null, notComing: true).Why);
        Assert.Equal("other-plan", planner.Cancel("sd-0", "window", null, notComing: true).Why);
        Assert.Equal(live, planner.Cancel(plan.Id, "window", null, notComing: true).Cancelled);
        Assert.Equal(live, planner.Current() is null);
    }

    [Fact]
    public void Preview_OfALiveUpgrade_ListsOnlyWhatIsCutOff_AndCountsWhatMoves()
    {
        var (planner, host) = Make();
        host.Set("claude-pty", ActivityClassifier.Working);   // an agent in a PTY terminal: moves
        host.Set("vim", ActivityClassifier.NeedsInput);       // moves
        host.Set("pipes", ActivityClassifier.Working);        // a /claude pipes process: cannot move
        host.CanMove("claude-pty", "vim");
        host.Other.Add(new LedgerTerminal(LedgerKinds.ExecId("e1"), ActivityClassifier.Working, null, "make") { Kind = LedgerKinds.Exec });
        host.Other.Add(new LedgerTerminal(LedgerKinds.ChatId(LedgerKinds.Acp, "s1"), ActivityClassifier.Idle, LedgerKinds.Acp, null) { Kind = LedgerKinds.Acp });

        var preview = planner.Preview(liveUpgrade: true);

        Assert.True(preview.Live);
        Assert.Equal(2, preview.Moving);
        Assert.Equal(1, preview.Total);
        Assert.Equal(["pipes"], preview.Terminals.Select(t => t.ProcessId));
        Assert.Equal(1, preview.Working);
        Assert.Equal(0, preview.NeedsInput);
        Assert.Equal(1, preview.Commands);
        Assert.Equal(1, preview.Chats);
        Assert.Equal(2, preview.Shells);
        var wire = Json(preview.Wire());
        Assert.Contains("\"liveUpgrade\":true", wire);
        Assert.Contains("\"moving\":2", wire);
        Assert.Contains("\"total\":1", wire);
    }

    [Fact]
    public void Preview_WhereEveryTerminalMoves_AndNothingRuns_IsQuiet()
    {
        var (planner, host) = Make();
        host.Set("a", ActivityClassifier.Working);
        host.Set("b", ActivityClassifier.NeedsInput);
        host.CanMove("a", "b");

        var preview = planner.Preview(liveUpgrade: true);

        Assert.Equal(0, preview.Total);
        Assert.Equal(2, preview.Moving);
        Assert.True(preview.Quiet);

        // A running PowerShell command is cut off even by a live upgrade: not quiet.
        host.Other.Add(new LedgerTerminal(LedgerKinds.ExecId("e1"), ActivityClassifier.Working, null, "make") { Kind = LedgerKinds.Exec });
        Assert.False(planner.Preview(liveUpgrade: true).Quiet);
    }

    /// <summary>What a deploy that runs by itself decides by: whose work it would cut off. What moves is not in it, what is idle is.</summary>
    [Fact]
    public void Preview_NamesEveryItemItCutsOff_WithItsFolderAndProject()
    {
        var (planner, host) = Make();
        host.Set("moves", ActivityClassifier.Working);
        host.Live.Add(new ShutdownTerminal("pipes", null, "claude", ActivityClassifier.Idle, "/work/one", "claude")
        {
            Chat = true, Record = new LedgerTerminal("pipes", ActivityClassifier.Idle, "claude", null) { Cwd = "/work/one" },
        });
        host.Live.Add(new ShutdownTerminal("shell", null, "bash", ActivityClassifier.Idle, "/srv/x")
        {
            Record = new LedgerTerminal("shell", ActivityClassifier.Idle, null, "bash") { Cwd = "/srv/x" },
        });
        host.Other.Add(new LedgerTerminal(LedgerKinds.ExecId("e1"), ActivityClassifier.Working, null, "make secret") { Kind = LedgerKinds.Exec, Folder = "/work/two" });
        host.Other.Add(new LedgerTerminal(LedgerKinds.ChatId(LedgerKinds.Acp, "s1"), ActivityClassifier.Idle, LedgerKinds.Acp, null) { Kind = LedgerKinds.Acp });
        host.CanMove("moves");

        var live = planner.Preview(liveUpgrade: true);
        (string, string, string?, string?)[] expected =
        [
            ("chat", "pipes", "/work/one", "one"), ("terminal", "shell", "/srv/x", null),
            ("command", "exec:e1", "/work/two", "two"), ("chat", "acp:s1", null, null),
        ];
        Assert.Equal(expected, live.Items.Select(i => (i.Kind, i.Id, i.Cwd, i.Project?.Name)).ToArray());
        Assert.True(live.ItemsComplete);
        var json = Json(live.Wire());
        Assert.Contains("\"project\":{\"key\":\"repo:/work/two\",\"name\":\"two\"}", json);
        Assert.DoesNotContain("make secret", json);

        Assert.Equal(5, planner.Preview().Items.Count); // a full stop ends the terminal that would have moved, too
    }

    /// <summary>Said only of a live upgrade, and what the window reads back.</summary>
    [Fact]
    public void Preview_SaysWhatIsNotSaved()
    {
        var (planner, host) = Make();
        host.CanMove();
        host.Readiness = host.Readiness with { NotSaved = "the disk is full" };

        var wire = System.Text.Json.JsonSerializer.SerializeToElement(planner.Preview(liveUpgrade: true).Wire());
        Assert.Equal("the disk is full", BeagleTerm.Utilities.UpgradeImpact.FromPreview(wire)!.NotSaved);
        Assert.Null(planner.Preview().NotSaved);
    }

    [Fact]
    public void Preview_WhenTheDaemonCannotUpgradeLive_IsTheFullStop_WithItsReason()
    {
        var (planner, host) = Make();
        host.Set("a", ActivityClassifier.Working);
        host.Readiness = LiveUpgradeReadiness.Unavailable("a terminal was started outside the PTY host");

        var preview = planner.Preview(liveUpgrade: true);

        Assert.False(preview.Live);
        Assert.Equal(1, preview.Total);
        Assert.Equal(0, preview.Moving);
        Assert.Equal("a terminal was started outside the PTY host", preview.LiveUnavailable);
        Assert.Contains("\"liveUpgrade\":false", Json(preview.Wire()));
    }

    [Fact]
    public void Preview_NotAskedAboutLive_IsTheFullStop_EvenWhenTheDaemonCould()
    {
        // BEAGLE_LIVE_UPGRADE=off on the replacer, or a window that predates the question: it will not try live.
        var (planner, host) = Make();
        host.Set("a", ActivityClassifier.Working);
        host.CanMove("a");

        var preview = planner.Preview();

        Assert.False(preview.Live);
        Assert.Equal(1, preview.Total);
        Assert.Null(preview.LiveUnavailable);
    }

    [Fact]
    public async Task ALivePlan_DoesNotWaitFor_DrainFor_OrParkTheTerminalsThatMove()
    {
        var (planner, host) = Make();
        host.Set("mover", ActivityClassifier.Working);
        host.Set("pipes", ActivityClassifier.Working);
        host.CanMove("mover");

        var r = await planner.AnnounceAsync(Replace(live: true));

        Assert.Equal(ShutdownPlanner.StatePending, r.Plan.State);
        Assert.True(r.Plan.Live);
        Assert.Equal(1, r.Plan.Moving);
        Assert.Equal(1, r.Plan.Working);
        // Nothing is held for the update: a new terminal moves with the others.
        Assert.False(r.Plan.Draining);
        Assert.Null(planner.Draining());
        // The mover is told it keeps running; the one that cannot move gets the until-idle note.
        Assert.Contains("keeps running", host.Mail.Single(m => m.Id == "mover").Text);
        Assert.DoesNotContain("keeps running", host.Mail.Single(m => m.Id == "pipes").Text);

        // Only the non-mover is waited for: it going idle proceeds, though the mover is still working.
        host.Set("pipes", ActivityClassifier.Idle);
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
    }

    private static LedgerTerminal Chat(string id, string state)
        => new(LedgerKinds.ChatId(LedgerKinds.Acp, id), state, LedgerKinds.Acp, null) { Kind = LedgerKinds.Acp };

    /// <summary>
    /// The hub, 2026-12-13: every terminal moved, an ACP chat was mid-turn, and the live plan proceeded at once
    /// ("nothing-running", "0 working") — the agent died with the old daemon. An ACP agent never moves, so a busy chat
    /// holds a live plan as a terminal that cannot move does: counted as working, waited for until the deadline.
    /// </summary>
    [Fact]
    public async Task ALivePlan_WhereEveryTerminalMoves_IsHeldByAWorkingChat_UntilItsDeadline()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var host = new Host();
        var planner = new ShutdownPlanner(host, time, startTimer: false);
        host.Set("a", ActivityClassifier.Working);
        host.CanMove("a");
        host.Other.Add(Chat("c5ac", ActivityClassifier.Working));

        var r = await planner.AnnounceAsync(Replace(live: true, untilIdle: false));

        Assert.Equal(ShutdownPlanner.StatePending, r.Plan.State);
        Assert.Equal(1, r.Plan.Working);
        Assert.Equal(1, r.Plan.BusyChats);
        Assert.Equal(1, r.Plan.Moving);
        Assert.Contains(r.Plan.Terminals, t => t.ProcessId == LedgerKinds.ChatId(LedgerKinds.Acp, "c5ac"));
        // A chat has no mailbox: nothing is mailed to it.
        Assert.DoesNotContain(host.Mail, m => m.Id.StartsWith("acp:", StringComparison.Ordinal));

        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StatePending, planner.Current()!.State);

        time.Advance(TimeSpan.FromSeconds(31));
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
        Assert.Equal("deadline", planner.Current()!.Trigger);
    }

    [Fact]
    public async Task AnUntilIdleLivePlan_WaitsForABusyChat_AndProceedsWhenItIsIdle()
    {
        var (planner, host) = Make();
        host.Set("a", ActivityClassifier.Working);
        host.CanMove("a");
        host.Other.Add(Chat("c1", ActivityClassifier.NeedsInput));   // a permission prompt up

        var r = await planner.AnnounceAsync(Replace(live: true));
        Assert.Equal(ShutdownPlanner.StatePending, r.Plan.State);
        Assert.Equal(1, r.Plan.NeedsInput);

        host.Other.Clear();
        host.Other.Add(Chat("c1", ActivityClassifier.Working));      // answered: back to work
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StatePending, planner.Current()!.State);

        host.Other.Clear();
        host.Other.Add(Chat("c1", ActivityClassifier.Idle));         // the turn ended
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
        Assert.Equal("idle", planner.Current()!.Trigger);
    }

    [Fact]
    public async Task AnIdleChat_DoesNotHoldALivePlan()
    {
        // Cutting an idle chat loses nothing its resume does not bring back: a live upgrade stays instant.
        var (planner, host) = Make();
        host.Set("a", ActivityClassifier.Working);
        host.CanMove("a");
        host.Other.Add(Chat("c1", ActivityClassifier.Idle));

        var r = await planner.AnnounceAsync(Replace(live: true));

        Assert.Equal(ShutdownPlanner.StateProceeding, r.Plan.State);
        Assert.Equal("nothing-running", r.Plan.Trigger);
    }

    [Fact]
    public void Preview_CountsABusyChat_AsTheWorkItIs_SoTheQuestionRecommendsLater()
    {
        var (planner, host) = Make();
        host.Set("a", ActivityClassifier.Idle);
        host.CanMove("a");
        host.Other.Add(Chat("c1", ActivityClassifier.Working));

        var preview = planner.Preview(liveUpgrade: true);

        // Sorted with the chats, not counted as a terminal: Total is what else is cut, and it must be 0 for the
        // upgrade to wait for the chat by itself rather than ask (LiveUpgradePolicy.Defers).
        Assert.Equal(1, preview.ChatClasses!.Value.Defers);
        Assert.Equal(0, preview.Total);
        Assert.True(preview.Defer);
        Assert.False(preview.Quiet);
        Assert.False(preview.NoImpact);
        Assert.Contains("\"recommendLater\":true", Json(preview.Wire()));
        var chat = Assert.Single(preview.Cuts, c => c.Kind == "chat");
        Assert.Equal(1, chat.Working);
    }

    [Fact]
    public async Task ALivePlan_WhereEverythingMoves_ProceedsAtOnce()
    {
        var (planner, host) = Make();
        host.Set("a", ActivityClassifier.Working);
        host.Set("b", ActivityClassifier.NeedsInput);
        host.CanMove("a", "b");

        var r = await planner.AnnounceAsync(Replace(live: true));

        Assert.Equal(ShutdownPlanner.StateProceeding, r.Plan.State);
    }

    [Fact]
    public async Task APlanTheRequesterWillNotTryLive_WaitsForEveryTerminal_AndDrains()
    {
        var (planner, host) = Make();
        host.Set("mover", ActivityClassifier.Working);
        host.CanMove("mover");

        var r = await planner.AnnounceAsync(Replace(live: false));

        Assert.False(r.Plan.Live);
        Assert.True(r.Plan.Draining);
        Assert.DoesNotContain("keeps running", host.Mail.Single().Text);
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StatePending, planner.Current()!.State);
    }

    [Fact]
    public async Task ALivePlan_WhoseDaemonCanNoLongerMove_WaitsForEveryTerminalAgain()
    {
        var (planner, host) = Make();
        host.Set("mover", ActivityClassifier.Working);
        host.Set("pipes", ActivityClassifier.Working);
        host.CanMove("mover");
        await planner.AnnounceAsync(Replace(live: true));

        // Something it cannot hand over started since: the replacer will fall back to a stop, so nothing is cut short.
        host.Readiness = LiveUpgradeReadiness.Unavailable("a terminal was started outside the PTY host");
        host.Set("pipes", ActivityClassifier.Idle);
        await planner.TickAsync();

        Assert.Equal(ShutdownPlanner.StatePending, planner.Current()!.State);
    }

    [Fact]
    public async Task AStop_IsNeverLive()
    {
        var (planner, host) = Make();
        host.Set("a", ActivityClassifier.Working);
        host.CanMove("a");

        var r = await planner.AnnounceAsync(new ShutdownRequest(ShutdownPlanner.ActionStop, "r", TimeSpan.FromSeconds(30), false, false,
            null, "window", LiveUpgrade: true));

        Assert.False(r.Plan.Live);
        Assert.DoesNotContain("keeps running", host.Mail.Single().Text);
    }

    [Fact]
    public void TheLiveNote_SaysTheTerminalKeepsRunning_AndAsksForNothing()
    {
        var text = ShutdownPlanner.LiveNoteText("replaced by a newer build", comesBack: true);
        Assert.Contains("keeps running", text);
        Assert.Contains("carry on", text);
        Assert.Contains("resumes its conversation by itself", text);
        Assert.DoesNotContain("resumes its conversation by itself", ShutdownPlanner.LiveNoteText("r", comesBack: false));
    }
}
