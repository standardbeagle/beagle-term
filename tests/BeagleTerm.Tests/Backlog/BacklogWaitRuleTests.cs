using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Fleet;
using Xunit;
using ProcInfo = BeagleTerm.SessionServer.AgentProcessDetector.ProcInfo;

namespace BeagleTerm.Tests.Backlog;

/// <summary>Which process trees behind an agent only wait (docs/design/backlog/DESIGN.md §5.2). Anything not recognised is unknown.</summary>
public sealed class BacklogWaitRuleTests
{
    private const int Terminal = 10, Agent = 11, Mcp = 12;
    private static readonly DateTime T0 = new(2026, 12, 28, 13, 0, 0, DateTimeKind.Utc);

    /// <summary>A process as the table has it (<see cref="AgentProcessDetector.ProcTableReader"/>): the program is its name, not its first argument.</summary>
    private static ProcInfo P(int pid, int parent, params string[] line) => new(pid, parent, line[0], line[1..], CpuTicks: 0);

    /// <summary>What the agent runs a command in.</summary>
    private static ProcInfo Command(int pid, int parent = Agent) => P(pid, parent, "/bin/bash", "-c", "source /x/snapshot.sh && eval '…'");

    /// <summary>A claude under its terminal's shell, with an MCP server, and <paramref name="more"/>.</summary>
    private static List<ProcInfo> Table(params ProcInfo[] more) =>
    [
        P(Terminal, 1, "bash", "--norc", "-m", "-c", "claude"), P(Agent, Terminal, "/x/bin/claude", "port the parser"), P(Mcp, Agent, "node", "mcp.js"), .. more,
    ];

    private static BacklogWaitWatch Watch(Func<int, string?>? terminalOf = null)
    {
        var watch = new BacklogWaitWatch { TerminalOf = terminalOf ?? (_ => null) };
        watch.Add(BookedRunWaits.All);
        return watch;
    }

    /// <summary>What it only waits for at the second look, when its helpers are known to be idle.</summary>
    private static string? Waits(List<ProcInfo> table, string? timer = null, params int[] others)
    {
        var watch = Watch();
        (string, int)[] terminals = [("p", Terminal), .. others.Select(o => ("p" + o, o))];
        watch.WaitsFor(terminals, table, mayWait: false, timer, T0);
        return watch.WaitsFor(terminals, table, mayWait: true, timer, T0.AddSeconds(30));
    }

    public static TheoryData<string, string> Recognised => new()
    {
        { "a fleet run", "bash /x/fleet-run --host buildhost1 --name suite -- ./test" },
        { "a fleet run", "/x/fleet-run hold --name x -- node test.js" },
        { "a tman run", "/x/tman run --name gate -- dotnet test" },
        { "a tman run", "tman gate" },
        { "a pull request's checks", "/usr/bin/gh pr checks 892 --watch --interval 60" },
        { "a pull request's checks", "bash /x/bin/gh run watch 12" },
        { "a timer", "sleep 1130" },
        { "a log it follows", "tail -n 0 -f run.log" },
    };

    [Theory]
    [MemberData(nameof(Recognised))]
    public void AWaitIsRecognised_WhateverRunsBeneathIt(string what, string line) =>
        Assert.Equal(what, Waits(Table(Command(20), P(21, 20, line.Split(' ')), P(22, 21, "dotnet", "build"))));

    [Theory]
    [InlineData("dotnet build")]
    [InlineData("python3 poll.py")]
    [InlineData("ssh host tman run -- ./test")]
    [InlineData("claude -p review")]
    [InlineData("tman run --no-queue -- npm run dev")]
    [InlineData("tman run --service -- npm run dev")]
    [InlineData("tman watch --json")]
    [InlineData("fleet-run hold --unbooked-ok --name x -- node test.js")]
    [InlineData("fleet-run watch-lines")]
    [InlineData("gh pr create")]
    [InlineData("grep -rn word /")]
    [InlineData("bash ./build.sh")]
    public void AnythingElseIsNot_AlsoBesideAWait(string line)
    {
        var other = P(21, 20, line.Split(' '));
        Assert.Null(Waits(Table(Command(20), other)));
        Assert.Null(Waits(Table(Command(20), other, P(22, 20, "sleep", "30"))));
        Assert.Null(Waits(Table(Command(20), other, Command(30), P(31, 30, "sleep", "30"))));
    }

    [Fact]
    public void WhatReadsAWaitsOutput_AndTheShellsAroundIt_AreNoWork()
    {
        Assert.Equal("a fleet run", Waits(Table(Command(20), P(21, 20, "bash", "/x/fleet-run", "--", "./test"), P(22, 20, "tee", "out.log"), P(23, 20, "tail", "-20"), Command(24, 20))));
        // What Claude Code's shells run for grep.
        Assert.Equal("a tman run", Waits(Table(Command(20), P(21, 20, "tman", "gate"), P(22, 20, "ugrep", "-G", "--ignore-files", "--hidden", "-I", "--exclude-dir=.git", "-E", "FAIL"))));
        Assert.Null(Waits(Table(Command(20), P(21, 20, "sleep", "5"), P(22, 20, "ugrep", "-G", "--hidden", "-rn", "word", "/x"))));
        Assert.Equal("a timer", Waits(Table(Command(20), P(21, 20, "timeout", "900", "bash", "-c", "x"), Command(22, 21), P(23, 22, "sleep", "30"))));
        // A script is a program of its own, whatever it runs just now: an unbooked fleet-run sleeps between its polls too.
        Assert.Null(Waits(Table(Command(20), P(21, 20, "bash", "wait.sh"), P(22, 21, "sleep", "30"))));
        Assert.Null(Waits(Table(Command(20), P(21, 20, "bash", "/x/fleet-run", "hold", "--unbooked-ok", "--", "x"), P(22, 21, "sleep", "30"))));
        // Nothing but a reader, or a shell that works by itself, is no wait.
        Assert.Null(Waits(Table(Command(20), P(21, 20, "cat"))));
        Assert.Null(Waits(Table(Command(20))));
        // A process whose command line cannot be read is named by the kernel, and may do anything.
        Assert.Null(Waits(Table(Command(20), P(21, 20, "dotnet"), P(22, 20, "sleep", "5"))));
    }

    [Fact]
    public void AWakeUpItScheduled_IsATimer_WhenNothingElseRuns()
    {
        Assert.Null(Waits(Table()));
        Assert.Equal("the time it set itself", Waits(Table(), "the time it set itself"));
        Assert.Null(Waits(Table(Command(20), P(21, 20, "dotnet", "build")), "the time it set itself"));
    }

    [Fact]
    public void EveryTerminalItStarted_HasToWaitToo()
    {
        var waits = P(40, 1, "bash", "/x/fleet-run", "--", "./test");
        Assert.Equal("a fleet run", Waits(Table(waits), null, 40));
        Assert.Null(Waits(Table(waits, P(50, 1, "npm", "run", "dev")), null, 40, 50));
        Assert.Null(Waits(Table(waits, P(50, 1, "bash")), null, 40, 50));
        Assert.Null(Waits(Table(waits), null, 40, 50)); // it is gone, or not of this host
    }

    [Fact]
    public void WhatElseRunsInItsTerminal_CountsToo() =>
        Assert.Null(Waits(Table(P(30, Terminal, "dotnet", "build"), Command(20), P(21, 20, "sleep", "30"))));

    [Fact]
    public void AHostWithoutCommandLines_CannotTell()
    {
        Assert.Null(Waits([.. Table(Command(20), P(21, 20, "sleep", "30")).Select(p => p with { Args = [], CpuTicks = -1 })], "a wake-up"));
        Assert.Null(Waits([], "a wake-up"));
    }

    [Fact]
    public void ItsOwnHelpers_HaveToBeIdle()
    {
        var watch = Watch();
        var used = 0L;
        string? Look(int seconds, bool mayWait = true) => watch.WaitsFor([("p", Terminal)],
            [.. Table(Command(20), P(21, 20, "sleep", "900")).Select(p => p.Pid == Mcp ? p with { CpuTicks = used } : p)], mayWait, null, T0.AddSeconds(seconds));

        Assert.Null(Look(0)); // one look says nothing of what they use
        Assert.Equal("a timer", Look(30));
        used += 3000; // a whole core
        Assert.Null(Look(60));
        Assert.Equal("a timer", Look(90));
    }

    [Fact]
    public void ACommandThatPolls_WaitsOn_AndOneThatGoesOnToWorkDoesNot()
    {
        var watch = Watch();
        string? Look(int seconds, params ProcInfo[] more) => watch.WaitsFor([("p", Terminal)], Table(more), mayWait: true, null, T0.AddSeconds(seconds));
        var sleeps = P(21, 20, "sleep", "30");
        var asks = P(22, 20, "curl", "-s", "host");
        Look(0, Command(20), sleeps);
        Assert.Equal("a timer", Look(30, Command(20), sleeps));
        Assert.Equal("a timer", Look(35, Command(20), asks));
        Assert.Null(Look(35, Command(20), sleeps, Command(30), asks with { ParentPid = 30 })); // another command is no poll of this one
        Assert.Equal("a timer", Look(40, Command(20), sleeps));
        Assert.Null(Look(61, Command(20), asks));
        // The agent went on in between: what it runs next is judged by itself.
        Assert.Equal("a timer", Look(65, Command(20), sleeps));
        Assert.Null(watch.WaitsFor([("p", Terminal)], Table(Command(20), sleeps), mayWait: false, null, T0.AddSeconds(66)));
        Assert.Null(Look(67, Command(20), asks));
    }

    /// <summary>`while ! dotnet test; do sleep 10; done`: what runs between the sleeps is work, however short.</summary>
    [Fact]
    public void ALoopThatWorksBetweenItsSleeps_KeepsTheSlot()
    {
        var watch = Watch();
        string? Look(int seconds, long shellUsed, ProcInfo runs) =>
            watch.WaitsFor([("p", Terminal)], Table(Command(20) with { CpuTicks = shellUsed }, runs), mayWait: true, null, T0.AddSeconds(seconds));
        ProcInfo sleeps = P(21, 20, "sleep", "10"), tests = P(22, 20, "dotnet", "test") with { CpuTicks = 900 };
        Look(0, 5, sleeps);
        Assert.Equal("a timer", Look(30, 5, sleeps));
        Assert.Null(Look(40, 5, tests));
        Assert.Null(Look(50, 1500, sleeps)); // the shell has the CPU of what ended in it
        Assert.Null(Look(65, 1500, tests));
        Assert.Null(Look(75, 3000, sleeps));
        Assert.Equal("a timer", Look(110, 3010, sleeps)); // it only sleeps by now

        // What the awaited run itself uses is not the agent's.
        var booked = Watch();
        string? Run(int seconds, long used) => booked.WaitsFor([("p", Terminal)],
            Table(Command(20), P(21, 20, "tman", "gate"), P(22, 21, "dotnet", "test") with { CpuTicks = used }), mayWait: true, null, T0.AddSeconds(seconds));
        Run(0, 0);
        Assert.Equal("a tman run", Run(30, 9000));
        Assert.Equal("a tman run", Run(60, 90000));
    }

    /// <summary>`tman gate &amp;&amp; gh pr checks 12 --watch`: the shell has the CPU of the run that ended in it, and did not work.</summary>
    [Fact]
    public void ARunThatEnded_IsNotTheWorkOfTheCommandThatWaitedForIt()
    {
        var watch = Watch();
        string? Look(int seconds, long shellUsed, ProcInfo runs) =>
            watch.WaitsFor([("p", Terminal)], Table(Command(20) with { CpuTicks = shellUsed }, runs), mayWait: true, null, T0.AddSeconds(seconds));
        Look(0, 5, P(21, 20, "tman", "gate"));
        Assert.Equal("a tman run", Look(30, 5, P(21, 20, "tman", "gate") with { CpuTicks = 9000 }));
        Assert.Equal("a pull request's checks", Look(35, 9500, P(22, 20, "gh", "pr", "checks", "12")));
        Assert.Equal("a pull request's checks", Look(70, 9510, P(22, 20, "gh", "pr", "checks", "12")));
    }

    /// <summary>What a loop in the background was seen to do is not forgotten because the agent runs something else, or looks come out of order.</summary>
    [Fact]
    public void ALoopThatWorks_IsKnownThroughOtherCommands_AndLateLooks()
    {
        var watch = Watch();
        string? Look(int seconds, long shellUsed, ProcInfo[] beside, bool mayWait = true) => watch.WaitsFor([("p", Terminal)],
            Table([Command(20) with { CpuTicks = shellUsed }, P(21, 20, "sleep", "10"), .. beside]), mayWait, null, T0.AddSeconds(seconds));
        ProcInfo[] Sleeps(int pid) => [Command(pid), P(pid + 1, pid, "sleep", "15")];
        Look(0, 5, []);
        Assert.Equal("a timer", Look(30, 5, Sleeps(30)));
        Assert.Null(Look(45, 1500, Sleeps(30)));
        Assert.Null(Look(50, 1500, [], mayWait: false));
        Assert.Null(Look(55, 1500, Sleeps(40)));
        Assert.Null(Look(54, 5, Sleeps(40))); // read its clock and its table before the one above
        Assert.Null(Look(60, 1500, Sleeps(40)));
        Assert.Equal("a timer", Look(95, 1500, Sleeps(50)));
    }

    /// <summary>`nohup dotnet test &amp;`, then `sleep 300`: the job left the tree, and works here.</summary>
    [Fact]
    public void AJobItLetGoOf_HasToBeIdleToo()
    {
        var used = 0L;
        string? Second(string? terminal, int parent)
        {
            var watch = Watch(pid => pid == 40 ? terminal : null);
            used = 0;
            string? Look(int seconds, params ProcInfo[] more)
            {
                used += 3000;
                return watch.WaitsFor([("p", Terminal)], Table([P(5, 1, "/usr/lib/systemd/systemd", "--user"), Command(20), P(21, 20, "sleep", "300"), .. more]),
                    mayWait: true, null, T0.AddSeconds(seconds));
            }
            ProcInfo Job() => P(40, parent, "dotnet", "test") with { CpuTicks = used };
            Look(0);
            Assert.Equal("a timer", Look(30));
            Look(35, Job());
            return Look(66, Job());
        }
        Assert.Null(Second("p", parent: 1));
        Assert.Null(Second("p", parent: 5)); // a user's systemd takes orphans over too
        Assert.Equal("a timer", Second("other", parent: 1));
        Assert.Equal("a timer", Second(null, parent: 1));
    }

    /// <summary>From the files of a process table to the answer: the shape is the reader's, not this test's.</summary>
    [Fact]
    public void AWaitIsRecognised_InATableReadFromProc()
    {
        using var dir = TestTempDir.Create("proc-waits");
        void Proc(int pid, int parent, params string[] line)
        {
            var at = Directory.CreateDirectory(Path.Combine(dir.Path, pid.ToString())).FullName;
            var comm = Path.GetFileName(line[0]);
            File.WriteAllText(Path.Combine(at, "stat"),
                $"{pid} ({comm}) S {parent} {pid} {pid} 0 -1 4194560 100 0 0 0 7 3 2 1 20 0 1 0 500 1000 200 18446744073709551615 0 0\n");
            File.WriteAllText(Path.Combine(at, "cmdline"), string.Join('\0', line) + "\0");
        }
        Proc(Terminal, 1, "/bin/bash");
        Proc(Agent, Terminal, "claude");
        Proc(Mcp, Agent, "node", "mcp.js");
        Proc(20, Agent, "/bin/bash", "-c", "source /x/snapshot.sh && eval '…'");
        Proc(21, 20, "bash", "/x/fleet-run", "--", "./test");
        Assert.Equal("a fleet run", Waits(new AgentProcessDetector.ProcTableReader(dir.Path).Walk()));
        Proc(21, 20, "ssh", "host", "./test");
        Assert.Null(Waits(new AgentProcessDetector.ProcTableReader(dir.Path).Walk()));
        Assert.Null(Waits(new AgentProcessDetector.ProcTableReader(dir.Path).Walk(), "the time it set itself"));
    }

    /// <summary>Known at the first look: the helpers were seen idle by the daemon before, and what worked between its waits still does.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheNextDaemonGoesOnFromWhatWasSeen(bool loopWorks)
    {
        var table = Table(Command(20), P(21, 20, "sleep", "30"));
        var before = Watch();
        before.WaitsFor([("p", Terminal)], table, mayWait: true, null, T0);
        if (loopWorks) table = [.. table.Select(p => p.Pid == 20 ? p with { CpuTicks = 100_000 } : p)];
        Assert.Equal(loopWorks ? null : "a timer", before.WaitsFor([("p", Terminal)], table, mayWait: true, null, T0.AddSeconds(30)));

        var handed = System.Text.Json.JsonSerializer.Deserialize<BacklogWaitWatch.Seen>(System.Text.Json.JsonSerializer.Serialize(before.Hand("p")));
        var next = Watch();
        next.TakeOver("p", handed);
        Assert.Equal(loopWorks ? null : "a timer", next.WaitsFor([("p", Terminal)], table, mayWait: true, null, T0.AddSeconds(35)));
        Assert.Null(Watch().WaitsFor([("p", Terminal)], table, mayWait: true, null, T0.AddSeconds(35)));
    }
}
