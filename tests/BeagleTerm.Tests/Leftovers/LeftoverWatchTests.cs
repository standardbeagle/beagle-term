using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Leftovers;
using BeagleTerm.SessionServer.Posts;
using Microsoft.Extensions.Time.Testing;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Leftovers;

/// <summary>
/// The lifecycle around the rule (<see cref="LeftoverWatch"/>), on a fake host: the grace, the modes, a terminal's end
/// waiving the grace, SIGTERM then SIGKILL, never a reused pid, Keep, and reading each process's facts once.
/// </summary>
public class LeftoverWatchTests
{
    private sealed class FakeHost : ILeftoverHost
    {
        public readonly Dictionary<int, ProcFacts> Table = [];
        public readonly List<(int Pid, int Signal)> Signals = [];
        public readonly HashSet<int> IgnoresTerm = [];

        /// <summary>Exited, and still in the table: nobody has collected them yet.</summary>
        public readonly HashSet<int> Uncollected = [];
        public int Reads;

        public uint Uid => 1000;
        public string? OwnCgroup => null;

        public IReadOnlyList<AgentProcessDetector.ProcInfo> Snapshot() =>
            Table.Values.Select(p => new AgentProcessDetector.ProcInfo(p.Pid, p.ParentPid, p.Name, p.Args)).ToList();

        public ProcFacts? Read(AgentProcessDetector.ProcInfo info)
        {
            Reads++;
            return Table.TryGetValue(info.Pid, out var f) ? f : null;
        }

        public long RssBytes(int pid) => 4096;

        public SignalOutcome Signal(int pid, ulong startTicks, int signal)
        {
            if (!Table.TryGetValue(pid, out var f)) return SignalOutcome.Gone;
            if (f.StartTicks != startTicks) return SignalOutcome.NotSame;
            Signals.Add((pid, signal));
            if (signal == 9 || !IgnoresTerm.Contains(pid)) Table.Remove(pid);
            return SignalOutcome.Sent;
        }

        public bool IsAlive(int pid, ulong startTicks) => Table.TryGetValue(pid, out var f) && f.StartTicks == startTicks && !Uncollected.Contains(pid);

        public void Add(ProcFacts p) => Table[p.Pid] = p;
    }

    private static ProcFacts Tail(int pid, string terminal, int agentPid, ulong start = 60) =>
        new(pid, 1, 1000, start, "tail", ["-F", "x.log"], null, new Dictionary<string, string>
        {
            ["BEAGLE_PROCESS_ID"] = terminal, ["BEAGLETERM_INSTANCE"] = "default", ["CLAUDE_PID"] = agentPid.ToString(),
        });

    private static ProcFacts Server(int pid, string terminal, int agentPid) =>
        new(pid, 1, 1000, 60, "node", ["server.js"], null, new Dictionary<string, string>
        {
            ["BEAGLE_PROCESS_ID"] = terminal, ["BEAGLETERM_INSTANCE"] = "default", ["CLAUDE_PID"] = agentPid.ToString(),
        });

    private static (LeftoverWatch Watch, FakeHost Host, FakeTimeProvider Time) Make(string? env = null, HashSet<string>? live = null)
    {
        var host = new FakeHost();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var watch = new LeftoverWatch(host, () => live ?? [], () => new HashSet<int>(), instance: "default", time: time, envMode: env);
        return (watch, host, time);
    }

    [Fact]
    public async Task ClearLeftover_IsEndedOnlyAfterTheGrace()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(Tail(70, "t1", agentPid: 50));

        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        time.Advance(LeftoverWatch.Grace - TimeSpan.FromSeconds(1));
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        time.Advance(TimeSpan.FromSeconds(1));
        var reaped = await watch.SweepAsync(CancellationToken.None);

        var r = Assert.Single(reaped);
        Assert.Equal(70, r.Pid);
        Assert.Equal("SIGTERM", r.Signal);
        Assert.Equal("t1", r.Terminal);
        Assert.Equal([(70, 15)], host.Signals);
    }

    /// <summary>Between fork and exec a child still shows its shell's command and environment, without the markers.</summary>
    [Fact]
    public void ALeftoverSeenBeforeItsExec_IsFoundAtTheNextLook()
    {
        var (watch, host, _) = Make(live: ["t1"]);
        var tail = Tail(70, "t1", agentPid: 50);
        host.Add(tail with { Name = "/bin/bash", Args = ["-c", "tail -F x.log &"], Env = new Dictionary<string, string>() });
        Assert.Empty(watch.List());

        host.Add(tail);
        Assert.Equal((70, "clear"), Assert.Single(watch.List().Select(e => (e.Pid, e.Kind))));
    }

    [Fact]
    public async Task ALeftoverThatHasExitedButIsStillInTheTable_IsNeitherListedNorEndedAgain()
    {
        var (watch, host, _) = Make(live: ["t1"]);
        host.Add(Tail(70, "t1", agentPid: 50));
        host.Add(Tail(71, "t1", agentPid: 50));
        Assert.Equal(2, watch.List().Count);

        host.Uncollected.Add(70);
        Assert.Equal(71, Assert.Single(watch.List()).Pid);
        var (reaped, _) = await watch.ReapNowAsync(null, CancellationToken.None);
        Assert.Equal(71, Assert.Single(reaped).Pid);
        Assert.Equal([(71, 15)], host.Signals);
    }

    /// <summary>A follower feeding a server is uncertain; once the server has exited, it is only a follower.</summary>
    [Fact]
    public void AnExitedServer_DoesNotKeepItsFollowerUncertain()
    {
        var (watch, host, _) = Make(live: ["t1"]);
        host.Add(Server(90, "t1", agentPid: 50));
        host.Add(Tail(91, "t1", agentPid: 50) with { ParentPid = 90 });
        Assert.All(watch.List(), e => Assert.Equal("uncertain", e.Kind));

        host.Uncollected.Add(90);
        Assert.Equal((91, "clear"), Assert.Single(watch.List().Select(e => (e.Pid, e.Kind))));
    }

    [Fact]
    public async Task UncertainLeftover_IsNeverEndedBySweep_ButIsListed()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(Server(90, "t1", agentPid: 50));
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace * 10);
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        Assert.Empty(host.Signals);
        Assert.Equal("uncertain", Assert.Single(watch.List()).Kind);
    }

    [Fact]
    public async Task LiveWork_IsNeverEnded()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(new ProcFacts(50, 10, 1000, 40, "claude", [], null, new Dictionary<string, string>()));
        host.Add(Tail(70, "t1", agentPid: 50));
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace * 10);
        await watch.SweepAsync(CancellationToken.None);
        Assert.Empty(host.Signals);
        Assert.Empty(watch.List());
    }

    [Fact]
    public async Task ReportMode_EndsNothing_OffMode_Too()
    {
        foreach (var env in new[] { "report", "off" })
        {
            var (watch, host, time) = Make(env: env, live: ["t1"]);
            host.Add(Tail(70, "t1", agentPid: 50));
            await watch.SweepAsync(CancellationToken.None);
            time.Advance(LeftoverWatch.Grace * 2);
            await watch.SweepAsync(CancellationToken.None);
            Assert.Empty(host.Signals);
            Assert.True(watch.PinnedByEnvironment);
            Assert.False(await watch.SetModeAsync(LeftoverMode.Auto));
        }
    }

    [Fact]
    public async Task ATerminalThatJustEnded_HasItsLeftoversEndedWithoutTheGrace()
    {
        var (watch, host, _) = Make();
        host.Add(new ProcFacts(70, 1, 1000, 60, "tail", ["-f", "log"], null, new Dictionary<string, string>
        {
            ["BEAGLE_PROCESS_ID"] = "t1", ["BEAGLETERM_INSTANCE"] = "default",
        }));
        watch.OnTerminalEnded("t1");
        var r = Assert.Single(await watch.SweepAsync(CancellationToken.None));
        Assert.Equal(70, r.Pid);
        Assert.Contains("terminal has ended", r.Reason);
    }

    [Fact]
    public async Task AFollowerThatIgnoresSigterm_GetsSigkill()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(Tail(70, "t1", agentPid: 50));
        host.IgnoresTerm.Add(70);
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace);
        var sweep = watch.SweepAsync(CancellationToken.None);
        for (var i = 0; i < 100 && !sweep.IsCompleted; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Yield();
            await Task.Delay(1);
        }
        var r = Assert.Single(await sweep.WaitAsync(TestTimeouts.Hang));
        Assert.Equal("SIGKILL", r.Signal);
        Assert.Equal([(70, 15), (70, 9)], host.Signals);
    }

    [Fact]
    public async Task AReusedPid_IsNeverSignalled()
    {
        var host = new FakeHost();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        host.Add(Tail(70, "t1", agentPid: 50, start: 60));
        // Between the judgement and the signal, pid 70 became another process: the host's start-time check refuses.
        var reusing = new ReusingHost(host);
        var watch = new LeftoverWatch(reusing, () => new HashSet<string> { "t1" }, () => new HashSet<int>(),
            instance: "default", time: time);
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace);
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        Assert.Equal(1, reusing.Refused);
    }

    /// <summary>Judges from the table, then answers every signal as though the pid had been reused.</summary>
    private sealed class ReusingHost(FakeHost inner) : ILeftoverHost
    {
        public int Refused;
        public uint Uid => inner.Uid;
        public string? OwnCgroup => null;
        public IReadOnlyList<AgentProcessDetector.ProcInfo> Snapshot() => inner.Snapshot();
        public ProcFacts? Read(AgentProcessDetector.ProcInfo info) => inner.Read(info);
        public long RssBytes(int pid) => 0;

        public SignalOutcome Signal(int pid, ulong startTicks, int signal)
        {
            Refused++;
            return SignalOutcome.NotSame;
        }

        public bool IsAlive(int pid, ulong startTicks) => inner.IsAlive(pid, startTicks);
    }

    [Fact]
    public async Task Keep_StopsReportingTheCurrentUncertainOnes()
    {
        var (watch, host, _) = Make(live: ["t1"]);
        host.Add(Server(90, "t1", agentPid: 50));
        await watch.SweepAsync(CancellationToken.None);
        Assert.Single(watch.List());
        watch.KeepCurrent();
        Assert.Empty(watch.List());
    }

    [Fact]
    public async Task ExplicitReap_OfANamedUncertainPid_EndsIt_AndSkipsWhatIsNotALeftover()
    {
        var (watch, host, _) = Make(live: ["t1"]);
        host.Add(Server(90, "t1", agentPid: 50));
        var (reaped, skipped) = await watch.ReapNowAsync([90, 4242], CancellationToken.None);
        Assert.Equal(90, Assert.Single(reaped).Pid);
        Assert.Equal([4242], skipped);
    }

    [Fact]
    public async Task FactsAreReadOncePerProcess()
    {
        var (watch, host, _) = Make(live: ["t1"]);
        for (var pid = 100; pid < 150; pid++) host.Add(Tail(pid, "t1", agentPid: 5000));
        host.Add(new ProcFacts(5000, 1, 1000, 1, "claude", [], null, new Dictionary<string, string>()));
        await watch.SweepAsync(CancellationToken.None);
        var first = host.Reads;
        await watch.SweepAsync(CancellationToken.None);
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal(51, first);
        Assert.Equal(first, host.Reads);
        host.Add(Tail(200, "t1", agentPid: 5000));
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal(first + 1, host.Reads);
    }

    // ---- live detached work, subtrees, one notice ------------------------------------------------------------------

    private static readonly Dictionary<string, string> DeadAgent = new()
    {
        ["BEAGLE_PROCESS_ID"] = "t1", ["BEAGLETERM_INSTANCE"] = "default", ["CLAUDE_PID"] = "3642362",
    };

    private static ProcFacts Proc(int pid, int ppid, string name, int session, ulong start, bool envReadable = true,
        Dictionary<string, string>? env = null) =>
        new(pid, ppid, 1000, start, name, [], null, env ?? DeadAgent, session, envReadable);

    private static (LeftoverWatch Watch, FakeHost Host, FakeTimeProvider Time, PostStore Store) MakeWithNotices(
        string? settingsPath = null, string? env = null)
    {
        var host = new FakeHost();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var store = new PostStore(null, time);
        var watch = new LeftoverWatch(host, () => new HashSet<string>(), () => new HashSet<int>(), instance: "default",
            settingsPath: settingsPath, time: time, envMode: env) { Notices = new HostNotices(store, time, "box") };
        return (watch, host, time, store);
    }

    private static List<Post> FoundNotices(PostStore store) =>
        store.List(Post.HostProjectKey).Where(p => p.Key == HostNotices.LeftoversFoundKey && p.InQueue).ToList();

    [Fact]
    public async Task ALiveDetachedJob_SpawningHelpersAfterItsAgentEnded_IsNeitherReportedNorEnded()
    {
        // The hub's codex exec: detached, non-dumpable, reparented to init; its agent is gone. Its helpers come and go.
        var (watch, host, time, store) = MakeWithNotices();
        host.Add(Proc(1183588, 1, "codex", session: 1183581, start: 1000, envReadable: false, env: []));
        for (var round = 0; round < 6; round++)
        {
            host.Table.Remove(2000 + round - 1);
            host.Add(Proc(2000 + round, 1183588, "codex-code-mode-host", session: 1183581, start: 1100 + (ulong)round));
            await watch.SweepAsync(CancellationToken.None);
            time.Advance(LeftoverWatch.Interval);
        }
        await watch.ChooseAsync(HostNotices.ActReapLeftovers); // even a stray Clean up finds nothing of it to end
        Assert.Empty(host.Signals);
        Assert.Empty(watch.List());
        Assert.Empty(FoundNotices(store));
    }

    [Fact]
    public async Task ARealFollower_AdoptedBySystemd_IsStillEnded()
    {
        var (watch, host, time, store) = MakeWithNotices();
        host.Add(Proc(1758, 1, "/usr/lib/systemd/systemd", session: 1758, start: 1, envReadable: false, env: []));
        host.Add(Proc(70, 1758, "tail", session: 70, start: 60));
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace);
        Assert.Equal(70, Assert.Single(await watch.SweepAsync(CancellationToken.None)).Pid);
        Assert.Empty(FoundNotices(store));
    }

    [Fact]
    public async Task AFollowerUnderALeftoverServer_IsNeverEndedBySweep()
    {
        var (watch, host, time, _) = MakeWithNotices();
        host.Add(Proc(90, 1, "node", session: 90, start: 60));
        host.Add(Proc(92, 90, "tail", session: 90, start: 62));
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace * 5);
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        Assert.Empty(host.Signals);
        Assert.All(watch.List(), e => Assert.Equal(("uncertain", 90), (e.Kind, e.Root)));
    }

    [Fact]
    public async Task OneNoticePerHost_PerSubtree_RaisedOnceAndUpdatedInPlace()
    {
        var (watch, host, time, store) = MakeWithNotices();
        // A server an agent left, whose helpers churn under it every minute.
        host.Add(Proc(90, 1, "node", session: 90, start: 60));
        host.Add(Proc(91, 90, "node", session: 90, start: 61));
        await watch.SweepAsync(CancellationToken.None);
        var first = Assert.Single(FoundNotices(store));
        Assert.Contains("1 leftover process on box", first.Title);
        Assert.Contains("and 1 process under it", first.Body);
        store.MarkRead([first.Id], null);

        for (var round = 0; round < 5; round++)
        {
            host.Table.Remove(round == 0 ? 91 : 300 + round - 1);
            host.Add(Proc(300 + round, 90, "node", session: 90, start: 100 + (ulong)round));
            time.Advance(LeftoverWatch.Interval);
            await watch.SweepAsync(CancellationToken.None);
        }
        var same = Assert.Single(FoundNotices(store));
        Assert.Equal(first.Id, same.Id);
        Assert.NotNull(same.ReadAt); // never re-raised for a helper of a root it already asked about

        // A new root is a new question: the same notice, raised again, listing both.
        host.Add(Proc(95, 1, "python3", session: 95, start: 200));
        time.Advance(LeftoverWatch.Interval);
        await watch.SweepAsync(CancellationToken.None);
        var both = Assert.Single(FoundNotices(store));
        Assert.Equal(first.Id, both.Id);
        Assert.Null(both.ReadAt);
        Assert.Contains("2 leftover processes on box", both.Title);
        store.MarkRead([both.Id], null);

        // A root that goes is taken out quietly.
        host.Table.Remove(95);
        time.Advance(LeftoverWatch.Interval);
        await watch.SweepAsync(CancellationToken.None);
        var fewer = Assert.Single(FoundNotices(store));
        Assert.Contains("1 leftover process on box", fewer.Title);
        Assert.NotNull(fewer.ReadAt);
    }

    [Fact]
    public async Task Keep_CoversTheRootsFutureChildren_AndSurvivesARestart()
    {
        using var dir = TestTempDir.Create("leftover-keep");
        var path = Path.Combine(dir.Path, "leftovers.json");
        var (watch, host, time, store) = MakeWithNotices(path);
        host.Add(Proc(90, 1, "node", session: 90, start: 60));
        await watch.SweepAsync(CancellationToken.None);
        Assert.Single(FoundNotices(store));

        await watch.ChooseAsync(HostNotices.ActKeepLeftovers);
        Assert.Empty(FoundNotices(store));
        host.Add(Proc(91, 90, "node", session: 90, start: 70));
        time.Advance(LeftoverWatch.Interval);
        await watch.SweepAsync(CancellationToken.None);
        Assert.Empty(watch.List());
        Assert.Empty(FoundNotices(store));

        // A restarted server reads the kept root back, and the default mode is not pinned by having saved it.
        for (var i = 0; i < 50 && !File.Exists(path); i++) await Task.Delay(20);
        var again = new LeftoverWatch(host, () => new HashSet<string>(), () => new HashSet<int>(), instance: "default",
            settingsPath: path, time: time);
        host.Add(Proc(92, 90, "node", session: 90, start: 80));
        Assert.Empty(again.List());
        Assert.DoesNotContain("\"mode\"", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task CleanUp_EndsOnlyWhatTheNoticeShowed()
    {
        var (watch, host, _, store) = MakeWithNotices();
        host.Add(Proc(90, 1, "node", session: 90, start: 60));
        host.Add(Proc(91, 90, "node", session: 90, start: 61));
        await watch.SweepAsync(CancellationToken.None);
        Assert.Single(FoundNotices(store));

        // Appeared after the notice was raised: the person never saw it.
        host.Add(Proc(95, 1, "python3", session: 95, start: 200));
        await watch.ChooseAsync(HostNotices.ActReapLeftovers);

        Assert.Equal([90, 91], host.Signals.Select(s => s.Pid).Order());
        Assert.True(host.Table.ContainsKey(95));
    }

    [Fact]
    public async Task TheModeIsSavedAndReadBack()
    {
        using var dir = TestTempDir.Create("leftover-mode");
        var path = Path.Combine(dir.Path, "leftovers.json");
        var host = new FakeHost();
        var first = new LeftoverWatch(host, () => new HashSet<string>(), () => new HashSet<int>(), instance: "default", settingsPath: path);
        Assert.Equal(LeftoverMode.Auto, first.Mode);
        Assert.True(await first.SetModeAsync(LeftoverMode.Report));
        var second = new LeftoverWatch(host, () => new HashSet<string>(), () => new HashSet<int>(), instance: "default", settingsPath: path);
        Assert.Equal(LeftoverMode.Report, second.Mode);
    }

    /// <summary>A terminal's own shell, whose session agents and tools run under: no agent marker, its parent init since the server that started it was replaced.</summary>
    private static ProcFacts Shell(int pid, string terminal) =>
        new(pid, 1, 1000, 60, "/bin/bash", ["--norc"], null, new Dictionary<string, string>
        {
            ["BEAGLE_PROCESS_ID"] = terminal, ["BEAGLETERM_INSTANCE"] = "default",
        }, pid);

    /// <summary>
    /// The hub, 30 Dec 2026: a live upgrade handed 36 terminals over, and the server that was ending swept once more 1.3 s later. It had
    /// none left, so it asked the user to clean up every running session.
    /// </summary>
    [Fact]
    public async Task AServerThatHandedItsTerminalsOver_JudgesNothing()
    {
        var host = new FakeHost();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 16, 43, 45, TimeSpan.Zero));
        var store = new PostStore(null, time);
        var live = new HashSet<string> { "t1", "t2" };
        var handed = false;
        var watch = new LeftoverWatch(host, () => live, () => new HashSet<int>(), instance: "default", time: time, settled: () => !handed)
            { Notices = new HostNotices(store, time, "box") };
        host.Add(Shell(80, "t1"));
        host.Add(Server(90, "t2", agentPid: 50)); // a real leftover, asked about before the upgrade
        await watch.SweepAsync(CancellationToken.None);
        Assert.Contains("1 leftover", Assert.Single(FoundNotices(store)).Title);

        handed = true;
        live.Clear();
        watch.OnTerminalEnded("t1"); // whatever it still hears
        time.Advance(LeftoverWatch.Grace * 2);
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        Assert.Empty(watch.List());
        await watch.ChooseAsync(HostNotices.ActReapLeftovers);
        Assert.Equal([80, 90], (await watch.ReapNowAsync([80, 90], CancellationToken.None)).Skipped);
        Assert.Empty(host.Signals);
        Assert.Contains("1 leftover", Assert.Single(FoundNotices(store)).Title); // the next server's to correct
    }

    [Fact]
    public async Task ATerminalTheServerDoesNotKnow_IsNoLeftover()
    {
        var (watch, host, time, store) = MakeWithNotices();
        host.Add(Shell(80, "from-before-a-restart"));
        host.Add(new ProcFacts(81, 80, 1000, 61, "claude", [], null, Shell(80, "from-before-a-restart").Env, 80));
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace * 2);
        await watch.SweepAsync(CancellationToken.None);
        Assert.Empty(watch.List());
        Assert.Empty(FoundNotices(store));
        Assert.Empty(host.Signals);
    }

    [Fact]
    public async Task ANoticeOfTheServerBefore_IsWithdrawnWhenNothingIsLeftOver()
    {
        var (before, host, time, store) = MakeWithNotices();
        host.Add(Server(90, "t1", agentPid: 50));
        await before.SweepAsync(CancellationToken.None);
        Assert.Single(FoundNotices(store));

        host.Table.Clear();
        var next = new LeftoverWatch(host, () => new HashSet<string>(), () => new HashSet<int>(), instance: "default", time: time)
            { Notices = new HostNotices(store, time, "box") };
        await next.SweepAsync(CancellationToken.None);
        Assert.Empty(FoundNotices(store));
    }

    /// <summary>The next server has not shown what the notice lists, so a press ends nothing; it brings the notice up to date instead.</summary>
    [Fact]
    public async Task CleanUpOnANoticeOfTheServerBefore_EndsNothing_AndAsksAnew()
    {
        var (before, host, time, store) = MakeWithNotices();
        host.Add(Server(90, "t1", agentPid: 50));
        host.Add(Server(91, "t1", agentPid: 50));
        await before.SweepAsync(CancellationToken.None);
        host.Table.Remove(90);

        var next = new LeftoverWatch(host, () => new HashSet<string>(), () => new HashSet<int>(), instance: "default", time: time)
            { Notices = new HostNotices(store, time, "box") };
        await next.ChooseAsync(HostNotices.ActReapLeftovers);
        Assert.Empty(host.Signals);
        Assert.Contains("1 leftover", Assert.Single(FoundNotices(store)).Title);
        await next.ChooseAsync(HostNotices.ActReapLeftovers);
        Assert.Equal([(91, 15)], host.Signals);
    }

    // ---- ended by proof, never by asking ---------------------------------------------------------------------------

    /// <summary>A named pid, too: the caller read a list, and what runs under the process may have changed since.</summary>
    [Fact]
    public async Task CleanUp_OfATreeWithARunningAgentInIt_IsRefused()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        // A script an agent left; the agent it started works on, under the dead one's markers.
        host.Add(Proc(90, 1, "bash", session: 80, start: 60));
        host.Add(Proc(91, 90, "claude", session: 80, start: 61));
        var (reaped, skipped) = await watch.ReapNowAsync([90], CancellationToken.None);
        Assert.Empty(reaped);
        Assert.Equal([90], skipped);
        Assert.Empty((await watch.ReapNowAsync(null, CancellationToken.None)).Reaped);
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace * 5);
        await watch.SweepAsync(CancellationToken.None);
        Assert.Empty(host.Signals);
    }

    [Fact]
    public async Task AServerWhoseAgentEnded_IsEndedAfterTheGrace_WithoutAQuestion()
    {
        var (watch, host, time, store) = MakeWithNotices();
        host.Add(Proc(90, 1, "npm", session: 80, start: 60));
        host.Add(Proc(91, 90, "node", session: 80, start: 61));
        host.Add(Proc(92, 91, "tail", session: 80, start: 62));
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        Assert.Empty(FoundNotices(store));
        time.Advance(LeftoverWatch.Grace);
        Assert.Equal([90, 91, 92], (await watch.SweepAsync(CancellationToken.None)).Select(r => r.Pid).Order());
        Assert.Empty(FoundNotices(store));
    }

    [Fact]
    public async Task ADetachedJob_IsLeftAloneWhileItWorks()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(Proc(90, 1, "python3", session: 90, start: 60)); // setsid: a session of its own
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace * 2);
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        Assert.Equal((90, "detached"), Assert.Single(watch.List().Select(e => (e.Pid, e.Kind))));
    }
}
