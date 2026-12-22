using BeagleTerm.SessionServer.Leftovers;
using Xunit;

namespace BeagleTerm.Tests.Leftovers;

/// <summary>
/// The ownership rule for leftover processes (<see cref="LeftoverRules"/>), on fake process tables. Each case is one the
/// hub actually had: a Monitor's <c>tail -F</c> and its <c>ugrep</c> whose Claude Code ended, a tool shell whose agent
/// was gone, a five-asks keepalive started outside BeagleTerm, a hold's follower, a BeagleTerm terminal's own shell
/// reparented to init.
/// </summary>
public class LeftoverRulesTests
{
    private const uint Me = 1000;
    private const string Instance = "default";

    private static ProcFacts P(int pid, int ppid, string name, ulong start = 100, string[]? args = null, uint uid = Me,
        string? cgroup = "/user.slice/user-1000.slice/session-1.scope", params (string Key, string Value)[] env) =>
        new(pid, ppid, uid, start, name, args ?? [], cgroup, env.ToDictionary(e => e.Key, e => e.Value));

    /// <summary>A process in a session, optionally non-dumpable (its environment unreadable, as codex makes itself).</summary>
    private static ProcFacts S(int pid, int ppid, string name, int session, ulong start, bool envReadable = true,
        string[]? args = null, params (string Key, string Value)[] env) =>
        new(pid, ppid, Me, start, name, args ?? [], "/user.slice/user-1000.slice/session-1.scope",
            env.ToDictionary(e => e.Key, e => e.Value), session, envReadable);

    private static (string, string) Term(string id) => ("BEAGLE_PROCESS_ID", id);
    private static (string, string) Inst(string name) => ("BEAGLETERM_INSTANCE", name);
    private static (string, string) Agent(int pid) => ("CLAUDE_PID", pid.ToString());
    private static (string, string) Session(string id) => ("CLAUDE_CODE_SESSION_ID", id);

    private static LeftoverContext Ctx(IEnumerable<ProcFacts> table, string[]? live = null, int[]? livePids = null, string[]? ended = null)
    {
        var byPid = table.ToDictionary(p => p.Pid);
        return new LeftoverContext
        {
            Uid = Me,
            Instance = Instance,
            LiveTerminals = new HashSet<string>(live ?? []),
            LiveTerminalPids = new HashSet<int>(livePids ?? []),
            EndedTerminals = new HashSet<string>(ended ?? []),
            Lookup = pid => byPid.GetValueOrDefault(pid),
        };
    }

    private static LeftoverVerdict Judge(ProcFacts p, LeftoverContext ctx) => LeftoverRules.Judge(p, ctx);

    [Fact]
    public void MonitorTail_WhoseAgentEnded_InALiveTerminal_IsClear()
    {
        // claude (pid 50) ran in terminal t1 and exited; its Monitor's tail and ugrep were reparented to init.
        var shell = P(10, 1, "/bin/bash", start: 10);
        var tail = P(70, 1, "tail", start: 60, args: ["-n", "+1", "-F", "/work/claude-1000/p/s/tasks/x.output"],
            env: [Term("t1"), Inst("default"), Agent(50), Session("s1")]);
        var ugrep = P(71, 1, "ugrep", start: 60, args: ["-G", "--line-buffered", "ready"],
            env: [Term("t1"), Inst("default"), Agent(50), Session("s1")]);
        var ctx = Ctx([shell, tail, ugrep], live: ["t1"], livePids: [10]);

        var v = Judge(tail, ctx);
        Assert.Equal(LeftoverKind.Clear, v.Kind);
        Assert.Equal("t1", v.Terminal);
        Assert.Equal("s1", v.AgentSession);
        Assert.Contains("agent (pid 50) has ended", v.Reason);
        Assert.Equal(LeftoverKind.Clear, Judge(ugrep, ctx).Kind);
    }

    [Fact]
    public void Follower_WhoseAgentIsRunning_IsLive_EvenWhenOrphaned()
    {
        // The Monitor's wrapper shell died but the agent still reads the tail through its socket.
        var claude = P(50, 10, "claude", start: 40);
        var tail = P(70, 1, "tail", start: 60, env: [Term("t1"), Inst("default"), Agent(50)]);
        Assert.Equal(LeftoverKind.Live, Judge(tail, Ctx([claude, tail], live: ["t1"], livePids: [10])).Kind);
    }

    [Fact]
    public void AgentPid_ReusedByAYoungerProcess_IsNotTheAgent()
    {
        // pid 50 belongs to something that started AFTER the tail: the tail's claude is gone.
        var impostor = P(50, 1, "python3", start: 900);
        var tail = P(70, 1, "tail", start: 60, env: [Term("t1"), Inst("default"), Agent(50)]);
        Assert.Equal(LeftoverKind.Clear, Judge(tail, Ctx([impostor, tail], live: ["t1"])).Kind);
    }

    [Fact]
    public void AgentToolShell_WhoseAgentEnded_IsClear()
    {
        var shell = P(80, 1, "/bin/bash", start: 60,
            args: ["-c", "source /home/u/.claude/shell-snapshots/snapshot-bash-1797-abc.sh 2>/dev/null || true && sleep 600"],
            env: [Term("t1"), Inst("default"), Agent(50)]);
        Assert.Equal(LeftoverKind.Clear, Judge(shell, Ctx([shell], live: ["t1"])).Kind);
    }

    [Fact]
    public void NonFollower_WhoseAgentEnded_IsOnlyUncertain()
    {
        // A dev server an agent started may be meant to outlive it: reported, never ended by the daemon.
        var server = P(90, 1, "python3", start: 60, args: ["-m", "http.server", "8766"], env: [Term("t1"), Inst("default"), Agent(50)]);
        var v = Judge(server, Ctx([server], live: ["t1"]));
        Assert.Equal(LeftoverKind.Uncertain, v.Kind);
        Assert.True(v.IsLeftover);
    }

    [Fact]
    public void WithoutAnAgentMarker_TheTerminalDecides()
    {
        var tail = P(70, 1, "tail", start: 60, args: ["-f", "build.log"], env: [Term("t1"), Inst("default")]);
        Assert.Equal(LeftoverKind.Live, Judge(tail, Ctx([tail], live: ["t1"])).Kind);
        Assert.Equal(LeftoverKind.Clear, Judge(tail, Ctx([tail], ended: ["t1"])).Kind);
        // A terminal this daemon never knew (it restarted without a handover) proves nothing.
        Assert.Equal(LeftoverKind.Uncertain, Judge(tail, Ctx([tail])).Kind);
    }

    [Fact]
    public void ATerminalsOwnShell_ReparentedToInit_IsLive()
    {
        // BeagleTerm's job-control bash is a session leader whose parent is init: that is not an orphan.
        var shell = P(10, 1, "/bin/bash", start: 10, args: ["--norc", "--noprofile", "-m", "-c", "…"],
            env: [Term("t1"), Inst("default"), Agent(50)]);
        Assert.Equal(LeftoverKind.Live, Judge(shell, Ctx([shell], live: ["t1"], livePids: [10])).Kind);
    }

    [Fact]
    public void AnythingUnderARunningTerminal_IsLive_WhateverItCarries()
    {
        var shell = P(10, 1, "/bin/bash", start: 10);
        var sub = P(20, 10, "/bin/bash", start: 20);
        var tail = P(30, 20, "tail", start: 30, env: [Term("t9"), Inst("default"), Agent(5)]);
        Assert.Equal(LeftoverKind.Live, Judge(tail, Ctx([shell, sub, tail], ended: ["t9"], livePids: [10])).Kind);
    }

    [Fact]
    public void StartedOutsideBeagleTerm_IsNeverJudged()
    {
        // The hub's five-asks keepalives: Claude Code's, its agent gone, but no BeagleTerm terminal started them.
        var keepalive = P(2406619, 1758, "tail", start: 60, args: ["-f", "/dev/null"],
            cgroup: "/user.slice/user-1000.slice/user@1000.service/app.slice/five-asks.service",
            env: [Agent(2378121), Session("604d")]);
        Assert.Equal(LeftoverKind.NotOurs, Judge(keepalive, Ctx([keepalive])).Kind);
    }

    [Fact]
    public void AnotherInstance_AnotherUser_AreNeverJudged()
    {
        var otherInstance = P(70, 1, "tail", start: 60, env: [Term("t1"), Inst("e2e"), Agent(50)]);
        Assert.Equal(LeftoverKind.NotOurs, Judge(otherInstance, Ctx([otherInstance], ended: ["t1"])).Kind);

        var otherUser = P(71, 1, "tail", start: 60, uid: 1001, env: [Term("t1"), Inst("default"), Agent(50)]);
        Assert.Equal(LeftoverKind.NotOurs, Judge(otherUser, Ctx([otherUser], ended: ["t1"])).Kind);

        // No instance variable is the default instance, as BeagleTermPaths reads it.
        var defaulted = P(72, 1, "tail", start: 60, env: [Term("t1"), Agent(50)]);
        Assert.Equal(LeftoverKind.Clear, Judge(defaulted, Ctx([defaulted], ended: ["t1"])).Kind);
    }

    [Theory]
    [InlineData("TMAN_RUN_ID", null)]
    [InlineData("TMAN_HOLD_ID", null)]
    [InlineData(null, "/user.slice/user-1000.slice/user@1000.service/app.slice/tman-63988ecc2224b819.scope")]
    [InlineData(null, "/user.slice/user-1000.slice/user@1000.service/app.slice/hc-hold-2dc97ece.service")]
    [InlineData(null, "/system.slice/docker-1a2b3c.scope")]
    public void TmanRunsHoldsAndContainers_OwnTheirOwn(string? marker, string? cgroup)
    {
        var env = new List<(string, string)> { Term("t1"), Inst("default"), Agent(50) };
        if (marker is not null) env.Add((marker, "r-1"));
        var p = P(70, 1, "tail", start: 60, cgroup: cgroup ?? "/user.slice/user-1000.slice/session-1.scope", env: [.. env]);
        Assert.Equal(LeftoverKind.NotOurs, Judge(p, Ctx([p], ended: ["t1"])).Kind);
    }

    [Fact]
    public void TheDaemonsOwnCgroup_IsNoEvidence()
    {
        // A daemon tman started (an E2E backend's) spawns every terminal in tman's scope: they are still its own.
        const string scope = "/user.slice/user-1000.slice/user@1000.service/app.slice/tman-1743e637cbedba86.scope";
        var p = P(70, 1, "tail", start: 60, cgroup: scope, env: [Term("t1"), Inst("default"), Agent(50)]);
        var ctx = Ctx([p], ended: ["t1"]);
        Assert.Equal(LeftoverKind.NotOurs, Judge(p, ctx).Kind);
        var own = new LeftoverContext
        {
            Uid = ctx.Uid, Instance = ctx.Instance, LiveTerminals = ctx.LiveTerminals, LiveTerminalPids = ctx.LiveTerminalPids,
            EndedTerminals = ctx.EndedTerminals, Lookup = ctx.Lookup, OwnCgroup = scope,
        };
        Assert.Equal(LeftoverKind.Clear, Judge(p, own).Kind);
    }

    [Theory]
    [InlineData("tail", true)]
    [InlineData("/usr/bin/tail", true)]
    [InlineData("ugrep", true)]
    [InlineData("sleep", true)]
    [InlineData("node", false)]
    [InlineData("bash", false)]
    public void Followers(string name, bool follower) =>
        Assert.Equal(follower, LeftoverRules.IsFollower(P(1, 1, name)));

    [Fact]
    public void UnreadableAgentMarker_IsUncertain()
    {
        var p = P(70, 1, "tail", start: 60, env: [Term("t1"), Inst("default"), ("CLAUDE_PID", "x")]);
        Assert.Equal(LeftoverKind.Uncertain, Judge(p, Ctx([p], ended: ["t1"])).Kind);
    }

    // ---- a process belongs to the parent that holds it ------------------------------------------------------------

    [Fact]
    public void ADetachedLiveJob_SpawningHelpersAfterItsAgentEnded_OwnsThem()
    {
        // The hub: an agent (pid 3642362, gone) started `codex exec` detached; codex is non-dumpable, so its environment
        // cannot be read, and it is reparented to init. Every helper it spawns afterwards inherits the dead agent's
        // markers. They are codex's live work, not the agent's leftovers.
        var codex = S(1183588, 1, "codex", session: 1183581, start: 500485910, envReadable: false, args: ["exec", "-C", "/w/sg5"]);
        var host = S(1432498, 1183588, "codex-code-mode-host", session: 1183581, start: 500688680, args: ["--listen", "grpc+stdio://"],
            env: [Term("t1"), Inst("default"), Agent(3642362), Session("s1")]);
        var waiter = S(1413889, 1183588, "python3", session: 1183581, start: 500688700, args: ["-c", "import os,select; os.pidfd_open(1)"],
            env: [Term("t1"), Inst("default"), Agent(3642362), Session("s1")]);
        var tool = S(1325185, 1432498, "ssh", session: 1183581, start: 500688800, args: ["-o", "BatchMode=yes", "buildhost3"],
            env: [Term("t1"), Inst("default"), Agent(3642362), Session("s1")]);
        var ctx = Ctx([codex, host, waiter, tool], ended: ["t1"]);

        Assert.Equal(LeftoverKind.NotOurs, Judge(codex, ctx).Kind);
        var v = Judge(host, ctx);
        Assert.Equal(LeftoverKind.Live, v.Kind);
        Assert.Contains("pid 1183588", v.Reason);
        Assert.Equal(LeftoverKind.Live, Judge(waiter, ctx).Kind);
        Assert.Equal(LeftoverKind.Live, Judge(tool, ctx).Kind); // a grandchild, through a live helper
    }

    [Fact]
    public void ANonDumpableParent_InAnotherSession_StillHoldsItsChild()
    {
        // A helper that setsid'd itself away from its live non-dumpable parent: the parent cannot be shown to have only
        // adopted it, so it is the parent's work (the safe side: never ended).
        var parent = S(500, 1, "codex", session: 500, start: 10, envReadable: false);
        var child = S(600, 500, "node", session: 600, start: 20, env: [Term("t1"), Inst("default"), Agent(50)]);
        Assert.Equal(LeftoverKind.Live, Judge(child, Ctx([parent, child], ended: ["t1"])).Kind);
    }

    [Theory]
    [InlineData(1, "/sbin/init", false)]          // init
    [InlineData(1758, "/usr/lib/systemd/systemd", false)] // the user's systemd, a subreaper (non-dumpable too)
    [InlineData(1758, "tman", true)]              // a readable process with no terminal marker, in another session
    public void AFollower_AdoptedByInitOrASubreaper_IsStillJudgedOnItsOwn(int adopterPid, string adopter, bool readable)
    {
        var reaper = S(adopterPid, 0, adopter, session: adopterPid, start: 1, envReadable: readable);
        var tail = S(70, adopterPid, "tail", session: 70, start: 60, args: ["-F", "x.output"], env: [Term("t1"), Inst("default"), Agent(50)]);
        var v = Judge(tail, Ctx([reaper, tail], live: ["t1"]));
        Assert.Equal(LeftoverKind.Clear, v.Kind);
        Assert.Equal(70, v.Root);
    }

    [Fact]
    public void AParentYoungerThanItsChild_OnlyAdoptedIt()
    {
        var adopter = S(800, 1, "supervisor", session: 70, start: 900, envReadable: false);
        var tail = S(70, 800, "tail", session: 70, start: 60, env: [Term("t1"), Inst("default"), Agent(50)]);
        Assert.Equal(LeftoverKind.Clear, Judge(tail, Ctx([adopter, tail], live: ["t1"])).Kind);
    }

    [Fact]
    public void UnderALeftover_AProcessIsPartOfThatSubtree_NamedByItsRoot()
    {
        // A dev server an agent left (reparented to init), and the follower and worker under it.
        var server = S(90, 1, "node", session: 90, start: 60, args: ["server.js"], env: [Term("t1"), Inst("default"), Agent(50)]);
        var worker = S(91, 90, "node", session: 90, start: 61, env: [Term("t1"), Inst("default"), Agent(50)]);
        var tail = S(92, 91, "tail", session: 90, start: 62, env: [Term("t1"), Inst("default"), Agent(50)]);
        var ctx = Ctx([server, worker, tail], live: ["t1"]);

        Assert.Equal((LeftoverKind.Uncertain, 90), (Judge(server, ctx).Kind, Judge(server, ctx).Root!.Value));
        Assert.Equal((LeftoverKind.Uncertain, 90), (Judge(worker, ctx).Kind, Judge(worker, ctx).Root!.Value));
        // By its own name a follower; the watch decides a subtree is clear only when all of it is.
        Assert.Equal((LeftoverKind.Clear, 90), (Judge(tail, ctx).Kind, Judge(tail, ctx).Root!.Value));
    }

    [Fact]
    public void ParseSession_ReadsField6()
    {
        const string stat = "4242 (we (ird) name) S 1 4240 4239 0 -1 4194560 120 0 0 0 1 2 0 0 20 0 1 0 987654 1000 200";
        Assert.Equal(4239, LinuxLeftoverHost.ParseSession(stat));
        Assert.Null(LinuxLeftoverHost.ParseSession("garbage"));
    }

    [Fact]
    public void ParseStartTicks_ReadsField22_PastANameWithParentheses()
    {
        const string stat = "4242 (we (ird) name) S 1 4242 4242 0 -1 4194560 120 0 0 0 1 2 0 0 20 0 1 0 987654 1000 200";
        Assert.Equal(987654UL, LinuxLeftoverHost.ParseStartTicks(stat));
        Assert.Null(LinuxLeftoverHost.ParseStartTicks("garbage"));
    }

    [Fact]
    public void ParseEnv_KeepsOnlyTheListedKeys()
    {
        var block = System.Text.Encoding.UTF8.GetBytes("PATH=/bin\0BEAGLE_PROCESS_ID=t1\0BEAGLE_PROCESS_TOKEN=secret\0CLAUDE_PID=50\0");
        var env = LinuxLeftoverHost.ParseEnv(block, LeftoverRules.Keys);
        Assert.Equal("t1", env["BEAGLE_PROCESS_ID"]);
        Assert.Equal("50", env["CLAUDE_PID"]);
        Assert.False(env.ContainsKey("BEAGLE_PROCESS_TOKEN"));
        Assert.False(env.ContainsKey("PATH"));
    }

    [Theory]
    [InlineData("A=1\0CLAUDE_PID=5=6\0CLAUDE_PID=7", "7")]          // the last one counts, and one with no NUL after it
    [InlineData("CLAUDE_PID\0XCLAUDE_PID=1\0CLAUDE_PIDX=2\0=3\0\0", null)]
    [InlineData("CLAUDE_PID=\0", "")]
    [InlineData("", null)]
    public void ParseEnv_TakesWholeKeysOnly(string block, string? value) =>
        Assert.Equal(value, LinuxLeftoverHost.ParseEnv(System.Text.Encoding.UTF8.GetBytes(block), LeftoverRules.Keys).GetValueOrDefault("CLAUDE_PID"));

    [Theory]
    [InlineData(100, true)]
    [InlineData(16 * 1024, true)]       // the marker is past the first buffer
    [InlineData(200 * 1024, true)]
    [InlineData(256 * 1024, false)]     // past what is read at all
    public void ReadEnv_ReadsAnEnvironmentOfAnySizeUpToItsLimit(int before, bool found)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "PAD=" + new string('x', before) + "\0CLAUDE_PID=50\0");
            Assert.Equal(found ? "50" : null, LinuxLeftoverHost.ReadEnv(path, LeftoverRules.Keys).GetValueOrDefault("CLAUDE_PID"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ReadEnv_MakesNoLargeArrayPerProcess()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "PATH=/bin\0CLAUDE_PID=50\0");
            LinuxLeftoverHost.ReadEnv(path, LeftoverRules.Keys);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 50; i++) LinuxLeftoverHost.ReadEnv(path, LeftoverRules.Keys);
            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 50 * 8 * 1024);
        }
        finally { File.Delete(path); }
    }
}
