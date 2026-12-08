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
        Assert.Contains("restarts this terminal by itself", text);
        Assert.DoesNotContain("restarts this terminal by itself", ShutdownPlanner.LiveNoteText("r", comesBack: false));
    }
}
