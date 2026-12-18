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
        var tail = P(70, 1, "tail", start: 60, args: ["-n", "+1", "-F", "/tmp/claude-1000/p/s/tasks/x.output"],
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
}
