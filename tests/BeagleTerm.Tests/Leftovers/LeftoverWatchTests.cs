using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Leftovers;
using BeagleTerm.SessionServer.Posts;
using Microsoft.Extensions.Time.Testing;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Leftovers;

/// <summary>
/// The lifecycle around the rule (<see cref="LeftoverWatch"/>), on a fake host: the grace, the modes, a terminal's end
/// waiving the grace, SIGTERM then SIGKILL, never a reused pid, whole trees, and reading each process's facts once.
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
        public readonly Dictionary<int, long> Cpu = [];
        public readonly HashSet<int> Connected = [];
        public readonly HashSet<int> CannotRead = [];
        public readonly HashSet<int> Unread = [];

        /// <summary>Called when a table is taken for the look right before a signal.</summary>
        public Action? BeforeSignals;
        public Action? Signalled;

        public uint Uid => 1000;
        public string? OwnCgroup => null;

        public IReadOnlyList<AgentProcessDetector.ProcInfo> Snapshot(bool fresh = false)
        {
            if (fresh) BeforeSignals?.Invoke();
            return Table.Values.Select(p => new AgentProcessDetector.ProcInfo(p.Pid, p.ParentPid, p.Name, p.Args, Cpu.GetValueOrDefault(p.Pid))).ToList();
        }

        public bool MayBeConnected(IReadOnlyCollection<int> pids) => pids.Any(Connected.Contains);

        public bool OutputIsUnread(int pid) => Unread.Contains(pid);

        public Func<int, IReadOnlyCollection<int>?> InputWriters() => _ => [];

        public ProcFacts? Read(AgentProcessDetector.ProcInfo info)
        {
            Reads++;
            return Table.TryGetValue(info.Pid, out var f) && !CannotRead.Contains(info.Pid) ? f : null;
        }

        public long RssBytes(int pid) => 4096;

        public SignalOutcome Signal(int pid, ulong startTicks, int signal)
        {
            if (!Table.TryGetValue(pid, out var f)) return SignalOutcome.Gone;
            if (f.StartTicks != startTicks) return SignalOutcome.NotSame;
            Signals.Add((pid, signal));
            Signalled?.Invoke();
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

    [Fact]
    public async Task WhatIsStillNeededByTheRecords_IsNeitherListedNorEnded()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        string? needed = "the worktree one still needs it";
        IReadOnlyCollection<int>? asked = null;
        watch.RecordsNow = () => (terminal, pids) => { Assert.Equal("t1", terminal); asked = pids; return needed; };
        host.Add(Tail(70, "t1", agentPid: 50));
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace);
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        Assert.Empty(watch.List());
        Assert.Equal([70], asked);

        needed = null;
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace);
        Assert.Equal(70, Assert.Single(await watch.SweepAsync(CancellationToken.None)).Pid);
    }

    [Fact]
    public async Task AProcessThatDetachesItselfAfterItWasSeen_IsLeftAloneWhileItWorks()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(Server(90, "t1", agentPid: 50) with { Session = 80 });
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        host.Table[90] = host.Table[90] with { Session = 90 };
        host.Cpu[90] = 1;
        time.Advance(LeftoverWatch.Grace);
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        Assert.Equal("detached", Assert.Single(watch.List()).Kind);
    }

    [Fact]
    public async Task AShellThatSurvivedItsTerminalsEnd_IsNoOpenTerminalAnyMore()
    {
        var (watch, host, time) = Make();
        host.Add(Server(90, "t1", agentPid: 50) with { Session = 90, HasTty = true });
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        Assert.Empty(watch.List());
        host.Table[90] = host.Table[90] with { HasTty = false };
        time.Advance(LeftoverWatch.Interval);
        Assert.Equal("detached", Assert.Single(watch.List()).Kind);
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
        public IReadOnlyList<AgentProcessDetector.ProcInfo> Snapshot(bool fresh = false) => inner.Snapshot(fresh);
        public bool MayBeConnected(IReadOnlyCollection<int> pids) => false;
        public bool OutputIsUnread(int pid) => false;
        public Func<int, IReadOnlyCollection<int>?> InputWriters() => _ => null;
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

    // ---- live detached work ------------------------------------------------------------------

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
        Assert.Empty((await watch.ReapNowAsync(null, CancellationToken.None)).Reaped);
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

    /// <summary>Alone for so long, looked at every minute as the server does.</summary>
    private static async Task<List<ReapedEntry>> SweepForAsync(LeftoverWatch watch, FakeTimeProvider time, TimeSpan span)
    {
        var ended = new List<ReapedEntry>();
        for (var left = span; left > TimeSpan.Zero; left -= LeftoverWatch.Interval)
        {
            time.Advance(LeftoverWatch.Interval);
            ended.AddRange(await watch.SweepAsync(CancellationToken.None));
        }
        return ended;
    }

    [Theory]
    [InlineData("idle", true)]
    [InlineData("works", false)]
    [InlineData("connected", false)]
    [InlineData("unreadable cpu", false)]
    [InlineData("starts children", false)]
    public async Task ADetachedJob_IsOverAfterHalfAnHourOfNothing(string how, bool over)
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(Proc(90, 1, "node", session: 90, start: 60));
        host.Add(Proc(91, 90, "node", session: 90, start: 61));
        if (how == "connected") host.Connected.Add(91);
        if (how == "unreadable cpu") host.Cpu[91] = -1;
        await watch.SweepAsync(CancellationToken.None);
        Assert.Empty(await SweepForAsync(watch, time, LeftoverWatch.IdleFor - LeftoverWatch.Interval));
        var ended = new List<ReapedEntry>();
        for (var minute = 0; minute < 40; minute++)
        {
            if (how == "works" && minute % 20 == 0) host.Cpu[91] = minute + 1;
            if (how == "starts children" && minute % 20 == 0) host.Add(Proc(200 + minute, 91, "sh", session: 90, start: 100));
            ended.AddRange(await SweepForAsync(watch, time, LeftoverWatch.Interval));
        }
        Assert.Equal(over ? [90, 91] : [], ended.Select(e => e.Pid).Order());
        if (over) Assert.All(ended, e => Assert.Contains("done nothing for 30 minutes", e.Reason));
    }

    /// <summary>The computer slept: nobody saw what the job did in between, and it did not get to do anything.</summary>
    [Fact]
    public async Task ANightAsleep_IsNoIdleTime()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(Proc(90, 1, "node", session: 90, start: 60));
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromHours(9));
        Assert.Empty(await SweepForAsync(watch, time, TimeSpan.FromMinutes(20)));
        Assert.NotEmpty(await SweepForAsync(watch, time, TimeSpan.FromMinutes(12)));
    }

    [Fact]
    public async Task AJobWithAnEndGiven_IsLeftAloneUntilThen_AndEndedAfterIt()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        var env = new Dictionary<string, string>(DeadAgent) { [LeftoverRules.UntilVar] = "2026-12-17T14:00:00Z" }; // two hours on
        host.Add(Proc(90, 1, "sleep", session: 80, start: 60, env: env));
        await watch.SweepAsync(CancellationToken.None);
        Assert.Empty(await SweepForAsync(watch, time, TimeSpan.FromMinutes(119)));
        Assert.Equal("detached", Assert.Single(watch.List()).Kind);
        Assert.Equal(90, Assert.Single(await SweepForAsync(watch, time, TimeSpan.FromMinutes(5))).Pid);
    }

    [Fact]
    public async Task ANamedDetachedJob_IsEnded_AndWhatIsNoLeftoverIsSkipped()
    {
        var (watch, host, _) = Make(live: ["t1"]);
        host.Add(Proc(90, 1, "node", session: 90, start: 60));
        Assert.Empty((await watch.ReapNowAsync(null, CancellationToken.None)).Reaped);
        var (reaped, skipped) = await watch.ReapNowAsync([90, 4242], CancellationToken.None);
        Assert.Equal(90, Assert.Single(reaped).Pid);
        Assert.Equal([4242], skipped);
    }

    /// <summary>An agent that starts in the tree between the look and the signal.</summary>
    [Fact]
    public async Task ATreeIsJudgedAgainRightBeforeItIsEnded()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(Proc(90, 1, "node", session: 80, start: 60));
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace);
        host.BeforeSignals = () => host.Add(Proc(91, 90, "claude", session: 80, start: 900));
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        Assert.Equal([90], (await watch.ReapNowAsync([90], CancellationToken.None)).Skipped);
        Assert.Empty(host.Signals);
    }

    [Theory]
    [InlineData("an open terminal")]
    [InlineData("another user's")]
    [InlineData("tman's")]
    [InlineData("another instance's")]
    [InlineData("cannot be read")]
    public async Task ATreeWithLiveWorkOfAnyKind_IsRefused(string what)
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(Proc(90, 1, "node", session: 80, start: 60));
        var child = Proc(91, 90, "vim", session: 80, start: 61);
        host.Add(what switch
        {
            "an open terminal" => child with { Session = 91, HasTty = true, Env = new Dictionary<string, string>() },
            "another user's" => child with { Uid = 0 },
            "tman's" => child with { Env = new Dictionary<string, string>(DeadAgent) { ["TMAN_RUN_ID"] = "r" } },
            "another instance's" => child with { Env = new Dictionary<string, string>(DeadAgent) { ["BEAGLETERM_INSTANCE"] = "e2e" } },
            _ => child,
        });
        if (what == "cannot be read") host.CannotRead.Add(91);
        await watch.SweepAsync(CancellationToken.None);
        Assert.Empty(await SweepForAsync(watch, time, TimeSpan.FromMinutes(45)));
        Assert.Equal([90], (await watch.ReapNowAsync([90], CancellationToken.None)).Skipped);
        Assert.Empty(watch.List());
        Assert.Empty(host.Signals);
    }

    /// <summary>In the table, but its details could not be read: that is no proof that the agent ended.</summary>
    [Fact]
    public async Task AnAgentThatCannotBeRead_HasNotEnded()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(new ProcFacts(50, 10, 1000, 40, "claude", [], null, new Dictionary<string, string>()));
        host.CannotRead.Add(50);
        host.Add(Tail(70, "t1", agentPid: 50));
        await watch.SweepAsync(CancellationToken.None);
        Assert.Empty(await SweepForAsync(watch, time, LeftoverWatch.Grace * 2));
        Assert.Empty(watch.List());
    }

    [Fact]
    public async Task WhatAPersonChoseToKeep_WhenTheServerStillAsked_IsKept()
    {
        using var dir = TestTempDir.Create("leftover-keep");
        var path = Path.Combine(dir.Path, "leftovers.json");
        await File.WriteAllTextAsync(path, """{"kept":[{"pid":90,"start":60}]}""");
        var (watch, host, time, _) = MakeWithNotices(path);
        host.Add(Proc(90, 1, "node", session: 80, start: 60));
        host.Add(Proc(91, 90, "node", session: 80, start: 61));
        await watch.SweepAsync(CancellationToken.None);
        Assert.Empty(await SweepForAsync(watch, time, TimeSpan.FromMinutes(45)));
        Assert.Empty(watch.List());
        Assert.True(await watch.SetModeAsync(LeftoverMode.Auto));
        Assert.Contains("\"pid\":90", await File.ReadAllTextAsync(path));
    }

    // ---- which terminals run ---------------------------------------------------------------------------------------

    private static ProcFacts Shell(int pid, string terminal, bool open = true) =>
        new(pid, 1, 1000, 60, "/bin/bash", ["--norc"], null, new Dictionary<string, string>
        {
            ["BEAGLE_PROCESS_ID"] = terminal, ["BEAGLETERM_INSTANCE"] = "default",
        }, pid, HasTty: open);

    /// <summary>
    /// The hub, 30 Dec 2026 10:43:46 AM: a live upgrade had handed 36 terminals over, and the server that was ending swept once more. It had
    /// none left, so it asked the user to clean up every running session. The same holds for the server that takes over, until it has them.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheHubAt1043_NothingIsFoundWhateverTheServerKnows(bool settled)
    {
        using var fixture = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(SourceTree.Root, "tests", "fixtures", "leftover-processes-1043.json")));
        var host = new FakeHost();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 16, 43, 46, TimeSpan.Zero));
        var store = new PostStore(null, time);
        var flagged = new List<LeftoverEntry>();
        foreach (var p in fixture.RootElement.GetProperty("processes").EnumerateArray())
        {
            var pid = p.GetProperty("pid").GetInt32();
            var env = new Dictionary<string, string> { ["BEAGLE_PROCESS_ID"] = p.GetProperty("terminal").GetString()! };
            if (p.TryGetProperty("agent", out var agent)) env["CLAUDE_PID"] = agent.GetInt32().ToString();
            var open = p.TryGetProperty("openTerminal", out _);
            host.Add(new ProcFacts(pid, p.GetProperty("parent").GetInt32(), 1000, (ulong)pid, p.GetProperty("name").GetString()!, [], null, env,
                open ? pid : 0, HasTty: open));
        }
        Assert.Equal(36, host.Table.Values.Count(p => p.IsOpenTerminal));
        // Even a server that wrongly thinks it knows its terminals, and that they all ended, touches none of them.
        var watch = new LeftoverWatch(host, () => new HashSet<string>(), () => new HashSet<int>(), instance: "default", time: time, settled: () => settled)
        {
            Notices = new HostNotices(store, time, "hub"), FateOf = _ => TerminalFate.Ended, Unproven = flagged.Add,
        };
        foreach (var t in host.Table.Values.Select(p => p.Env["BEAGLE_PROCESS_ID"]).Distinct()) watch.OnTerminalEnded(t);
        await watch.SweepAsync(CancellationToken.None);
        Assert.Empty(await SweepForAsync(watch, time, TimeSpan.FromMinutes(45)));
        Assert.Empty(watch.List());
        Assert.Empty((await watch.ReapNowAsync([.. host.Table.Keys], CancellationToken.None)).Reaped);
        Assert.Empty(host.Signals);
        Assert.Empty(store.List(Post.HostProjectKey));
        Assert.Empty(flagged);
    }

    /// <summary>Handing over, or not done taking over: the same, and what it saw meanwhile counts towards no grace.</summary>
    [Fact]
    public async Task AServerThatDoesNotKnowItsTerminals_JudgesReportsAndEndsNothing()
    {
        var host = new FakeHost();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 16, 43, 45, TimeSpan.Zero));
        var store = new PostStore(null, time);
        var settled = false;
        var watch = new LeftoverWatch(host, () => new HashSet<string>(), () => new HashSet<int>(), instance: "default", time: time, settled: () => settled)
            { Notices = new HostNotices(store, time, "box") };
        host.Add(Tail(70, "t1", agentPid: 50));
        await watch.SweepAsync(CancellationToken.None);
        Assert.Empty(await SweepForAsync(watch, time, LeftoverWatch.Grace * 3));
        Assert.Empty(watch.List());
        Assert.Equal([70], (await watch.ReapNowAsync([70], CancellationToken.None)).Skipped);
        Assert.Empty(host.Signals);
        Assert.Empty(store.List(Post.HostProjectKey));

        settled = true;
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        Assert.Equal(70, Assert.Single(await SweepForAsync(watch, time, LeftoverWatch.Grace)).Pid);
    }

    /// <summary>The upgrade begins while the sweep is on its way through the trees.</summary>
    [Fact]
    public async Task AHandOverThatBeginsInTheMiddleOfASweep_StopsIt()
    {
        var host = new FakeHost();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 16, 43, 45, TimeSpan.Zero));
        var settled = true;
        var watch = new LeftoverWatch(host, () => new HashSet<string>(), () => new HashSet<int>(), instance: "default", time: time, settled: () => settled);
        host.Add(Tail(70, "t1", agentPid: 50));
        host.Add(Tail(71, "t1", agentPid: 50));
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace);
        host.Signalled = () => settled = false;
        Assert.Single(await watch.SweepAsync(CancellationToken.None));
        Assert.Single(host.Signals);
    }

    [Theory]
    [InlineData(nameof(TerminalFate.Unknown), "unproven")]
    [InlineData(nameof(TerminalFate.Open), null)]
    [InlineData(nameof(TerminalFate.Ended), "clear")]
    public async Task ATerminalTheServerNeverHad_IsLookedUp(string found, string? kind)
    {
        var fate = Enum.Parse<TerminalFate>(found);
        var (watch, host, time, store) = MakeWithNotices();
        var flagged = new List<LeftoverEntry>();
        watch.FateOf = _ => fate;
        watch.Unproven = flagged.Add;
        host.Add(Shell(80, "from-before-a-restart", open: false) with { Name = "node", Session = 0, Args = ["--token", "x"] });
        await watch.SweepAsync(CancellationToken.None);
        Assert.Empty(flagged); // one look may come before the news of the terminal's end
        Assert.Equal(kind, watch.List().SingleOrDefault()?.Kind);

        var ended = await SweepForAsync(watch, time, LeftoverWatch.Grace * 3);
        Assert.Equal(fate == TerminalFate.Ended ? 1 : 0, ended.Count);
        if (fate != TerminalFate.Unknown) { Assert.Empty(flagged); return; }
        var fault = Assert.Single(flagged); // once, not at every sweep
        Assert.Equal(80, fault.Pid);
        Assert.DoesNotContain("token", fault.Command);
        Assert.Equal([80], (await watch.ReapNowAsync([80], CancellationToken.None)).Skipped);
        Assert.Empty(store.List(Post.HostProjectKey)); // a fault of ours: nobody is asked about a pid
    }

    /// <summary>A crash hands nothing on. The ids saved while they ran are what shows that a terminal was one of this computer's.</summary>
    [Fact]
    public async Task AServerThatStartsAfterACrash_KnowsTheTerminalsOfTheOneBefore()
    {
        using var dir = TestTempDir.Create("leftovers");
        var path = Path.Combine(dir.Path, "leftovers.json");
        var host = new FakeHost();
        var before = new LeftoverWatch(host, () => new HashSet<string> { "ran" }, () => new HashSet<int>(), instance: "default", settingsPath: path);
        before.OnTerminalEnded("over");
        await before.SweepAsync(CancellationToken.None);
        var after = new LeftoverWatch(host, () => new HashSet<string>(), () => new HashSet<int>(), instance: "default", settingsPath: path);
        Assert.Equal((true, true, false), (after.HasSeen("ran"), after.HasSeen("over"), after.HasSeen("never")));
        var written = File.GetLastWriteTimeUtc(path);
        await before.SweepAsync(CancellationToken.None);
        Assert.Equal(written, File.GetLastWriteTimeUtc(path)); // nothing new, nothing written
    }

    /// <summary>The list it goes to forgets after a day.</summary>
    [Fact]
    public async Task AnUnprovenProcess_IsSaidAgainWhileItRuns()
    {
        var (watch, host, time, _) = MakeWithNotices();
        var flagged = new List<LeftoverEntry>();
        watch.Unproven = flagged.Add;
        host.Add(Shell(80, "unknown", open: false) with { Name = "node", Session = 0 });
        await SweepForAsync(watch, time, LeftoverWatch.SayAgainAfter - TimeSpan.FromMinutes(5));
        Assert.Single(flagged);
        await SweepForAsync(watch, time, TimeSpan.FromMinutes(10));
        Assert.Equal(2, flagged.Count);
    }

    /// <summary>What was refused at the last look is said, not left out of both lists.</summary>
    [Fact]
    public async Task ANamedProcessRefusedAtTheLastLook_IsSaidToBeSkipped()
    {
        var (watch, host, _) = Make(live: ["t1"]);
        host.Add(Server(90, "t1", agentPid: 50));
        host.BeforeSignals = () => host.Add(new ProcFacts(91, 90, 1000, 70, "claude", [], null, new Dictionary<string, string>()));
        var (reaped, skipped) = await watch.ReapNowAsync([90], CancellationToken.None);
        Assert.Empty(reaped);
        Assert.Equal([90], skipped);
    }

    /// <summary>What a terminal left just before the upgrade, and what was ended so far, are known to the next server.</summary>
    [Fact]
    public async Task TheNextServer_KnowsWhatTheLastOneSaw()
    {
        var (before, host, time) = Make();
        host.Add(Tail(70, "t0", agentPid: 50));
        before.OnTerminalEnded("t0");
        Assert.Single(await before.SweepAsync(CancellationToken.None));
        before.OnTerminalEnded("t1");
        host.Add(Shell(80, "t1", open: false) with { Name = "node", Session = 0 });

        var (after, _, _) = Make();
        var handed = System.Text.Json.JsonSerializer.Deserialize<HandedLeftovers>(System.Text.Json.JsonSerializer.Serialize(before.Export()))!;
        var next = new LeftoverWatch(host, () => new HashSet<string>(), () => new HashSet<int>(), instance: "default", time: time);
        next.Import(handed);
        Assert.Equal(70, Assert.Single(next.Ended).Pid);
        Assert.Equal((80, "clear"), Assert.Single(next.List().Select(e => (e.Pid, e.Kind))));
        Assert.Empty(after.Ended);
    }

    // ---- what is said ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task WhatWasEnded_IsKeptWithItsOwnerAndProof_AndSaidOnceQuietly()
    {
        var (watch, host, time, store) = MakeWithNotices();
        host.Add(Proc(90, 1, "node", session: 80, start: 60) with { Args = ["server.js", "--key=hidden"] });
        await watch.SweepAsync(CancellationToken.None);
        await SweepForAsync(watch, time, LeftoverWatch.Grace);
        var ended = Assert.Single(watch.Ended);
        Assert.Equal((90, "t1", time.GetUtcNow()), (ended.Pid, ended.Terminal, ended.At));
        Assert.Contains("agent (pid 3642362) has ended", ended.Reason);
        Assert.DoesNotContain("hidden", ended.Command);
        var notice = Assert.Single(store.List(Post.HostProjectKey));
        Assert.Equal(HostNotices.LeftoversReapedKey, notice.Key);
        Assert.Empty(notice.Actions);
        Assert.DoesNotContain("hidden", notice.Body);
    }

    /// <summary>The question of an older server lists sessions that may be live: it goes at the start, and again if that server puts it up after.</summary>
    [Fact]
    public async Task TheQuestionOfAnOlderServer_IsWithdrawn_AndAPressOnItEndsNothing()
    {
        var (watch, host, _, store) = MakeWithNotices();
        host.Add(Proc(90, 1, "node", session: 80, start: 60));
        void Ask() => store.Add(new Post("", Post.HostProjectKey, "box", "action", "warning", "beagleterm.server", HostNotices.LeftoversFoundKey,
            "36 leftover processes on box", "", null, [new PostAction("reap", "Clean up", "event"), new PostAction("keep", "Keep", "event")],
            new PostFrom(null, "BeagleTerm", null), default, default, null, null, Scope: Post.HostScope, Demand: "decide"));
        Ask();
        Assert.Single(FoundNotices(store));
        watch.Notices!.ClearStale();
        Assert.Empty(FoundNotices(store));

        Ask();
        await watch.SweepAsync(CancellationToken.None);
        Assert.Empty(FoundNotices(store));

        Ask();
        var pressed = store.Press(Assert.Single(FoundNotices(store)).Id, "reap");
        Assert.True(watch.Notices.OnPressed(pressed!));
        Assert.Empty(FoundNotices(store));
        Assert.Empty(host.Signals);
    }

    /// <summary>31 Dec 2026: followers without parent and reader, whose agent runs on.</summary>
    [Fact]
    public async Task AFollowerNobodyReads_IsEndedByTheNextSweep_WhileItsAgentRuns()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(new ProcFacts(50, 10, 1000, 40, "claude", [], null, new Dictionary<string, string>()));
        host.Add(Tail(70, "t1", agentPid: 50));
        host.Add(Tail(71, "t1", agentPid: 50));
        host.Unread.Add(70);

        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        Assert.Equal((70, "clear"), Assert.Single(watch.List().Select(e => (e.Pid, e.Kind))));
        time.Advance(LeftoverWatch.UnreadGrace - TimeSpan.FromSeconds(1));
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        time.Advance(LeftoverWatch.Interval - LeftoverWatch.UnreadGrace + TimeSpan.FromSeconds(1));
        Assert.Equal(70, Assert.Single(await watch.SweepAsync(CancellationToken.None)).Pid);
        Assert.Equal([(70, 15)], host.Signals);
    }

    [Fact]
    public async Task AFollowerThatIsReadAtTheLastLook_IsLeftAlone()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(new ProcFacts(50, 10, 1000, 40, "claude", [], null, new Dictionary<string, string>()));
        host.Add(Tail(70, "t1", agentPid: 50));
        host.Unread.Add(70);
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal((70, "clear"), Assert.Single(watch.List().Select(e => (e.Pid, e.Kind))));
        host.BeforeSignals = () => host.Unread.Clear();
        time.Advance(LeftoverWatch.Interval);
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        Assert.Empty(host.Signals);
    }

    [Fact]
    public async Task ManyEqualProcesses_AreToldToTheirTerminal_OnceAnHour_AndNotEnded()
    {
        var (watch, host, time) = Make(live: ["t1", "t2"]);
        var told = new List<(string Terminal, string Text)>();
        watch.Tell = (terminal, text, _) => { told.Add((terminal, text)); return Task.FromResult(true); };
        host.Add(new ProcFacts(50, 10, 1000, 40, "claude", [], null, new Dictionary<string, string>()));
        ProcFacts Worker(int pid, string terminal, string argument) => Server(pid, terminal, agentPid: 50) with { Args = [argument] };
        for (var i = 0; i < LeftoverWatch.ManyEqual - 1; i++)
        {
            host.Add(Worker(1000 + i, "t1", "--key=not-for-mail"));
            host.Add(Worker(2000 + i, "t2", "same"));
            host.Add(Worker(3000 + i, "t1", $"different-{i}"));
        }
        await watch.SweepAsync(CancellationToken.None);
        Assert.Empty(told);

        host.Add(Worker(1999, "t1", "--key=not-for-mail"));
        await watch.SweepAsync(CancellationToken.None);
        var (to, text) = Assert.Single(told);
        Assert.Equal("t1", to);
        Assert.Contains($"{LeftoverWatch.ManyEqual} `node` processes", text);
        Assert.DoesNotContain("not-for-mail", text);

        time.Advance(LeftoverWatch.TellAgainAfter - TimeSpan.FromSeconds(1));
        await watch.SweepAsync(CancellationToken.None);
        Assert.Single(told);
        time.Advance(TimeSpan.FromSeconds(1));
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal(2, told.Count);
        Assert.Empty(host.Signals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMessageThatDidNotLand_IsSentAgain_AndHoldsNoCleanUpBack(bool throws)
    {
        var (watch, host, time) = Make(live: ["t1"]);
        var (sent, lands) = (0, false);
        watch.Tell = (_, _, _) =>
        {
            sent++;
            return lands ? Task.FromResult(true) : throws ? Task.FromException<bool>(new IOException()) : Task.FromResult(false);
        };
        host.Add(new ProcFacts(50, 10, 1000, 40, "claude", [], null, new Dictionary<string, string>()));
        for (var i = 0; i < LeftoverWatch.ManyEqual; i++)
        {
            host.Add(Tail(100 + i, "t1", agentPid: 50));
            host.Unread.Add(100 + i);
            host.Add(Server(1000 + i, "t1", agentPid: 50));
        }
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal(2, sent);
        time.Advance(LeftoverWatch.Interval);
        Assert.Equal(LeftoverWatch.ManyEqual, (await watch.SweepAsync(CancellationToken.None)).Count);
        Assert.Equal(4, sent);

        lands = true;
        for (var i = 0; i < 3; i++) await watch.SweepAsync(CancellationToken.None);
        Assert.Equal(5, sent); // the servers only: the followers are gone
    }
}
