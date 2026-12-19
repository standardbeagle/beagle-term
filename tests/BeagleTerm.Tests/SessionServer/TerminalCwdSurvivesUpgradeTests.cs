using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A terminal's working directory survives a daemon upgrade — the live one (<c>--adopt</c>) and the restart a
/// non-adoptable one becomes. Agent CLIs file conversations by directory (<c>claude --continue</c> picks the newest
/// conversation OF its directory), so a terminal placed or restarted in the wrong one resumes the wrong chat or none.
/// The decisions are the daemon's (<see cref="WorkCwd"/>); the window only passes facts.
/// </summary>
public sealed class TerminalCwdSurvivesUpgradeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bt-cwd-upgrade-" + Guid.NewGuid().ToString("N")[..8]);

    public TerminalCwdSurvivesUpgradeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Dir(string name)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>The OS answers from a table: pid → directory. Nothing is in front of the shell.</summary>
    private sealed class TableCwd(Dictionary<int, string> cwds) : IProcessCwdReader
    {
        public string? CwdOf(int pid) => cwds.TryGetValue(pid, out var cwd) ? cwd : null;
        public int? ForegroundChildOf(int rootPid) => null;
    }

    private sealed class SilentStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { }
    }

    private sealed class IdlePty(int pid) : IPtyConnection
    {
        public Stream ReaderStream { get; } = new SilentStream();
        public Stream WriterStream { get; } = Stream.Null;
        public int Pid => pid;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }
    }

    private static ManagedProcess Terminal(string id, string command, int pid, IProcessCwdReader reader,
        IReadOnlyList<AgentProcessDetector.ProcInfo>? table = null, params string[] args) => new(
        new ProcessModel
        {
            Id = id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = command, Args = args, Pid = pid,
            Name = command, StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        },
        new IdlePty(pid), onExited: null)
    {
        ProcessTable = () => table ?? [],
        CwdReader = reader,
    };

    private ProcessRpcHandler Daemon(string? projectDir = null) => new(new(), new())
    {
        NameMemory = new TerminalNameMemory(Path.Combine(_dir, "terminal-names.json")),
        ProjectOfCwd = cwd => projectDir is not null && cwd == projectDir ? ("k", "the-project") : null,
    };

    private static string Osc7(string path)
    {
        var url = path.Replace('\\', '/');
        return "7;file://localhost" + (url.StartsWith('/') ? url : "/" + url);
    }

    // ---- the live upgrade: what the adopter knows of where a terminal is --------------------------------------

    /// <summary>
    /// A PowerShell's <c>Set-Location</c> never moves its process's own directory: the shell's report (OSC 7) is the
    /// only fact that says where it is. It was not handed over, so after a live upgrade the terminal was placed back
    /// where it started — the wrong project on the terminal list, and the wrong place for anything opened beside it.
    /// </summary>
    [Fact]
    public void WhatTheShellReported_IsHandedToTheAdopter()
    {
        var start = Dir("start");
        var project = Dir("project");
        var os = new TableCwd(new() { [4242] = start });

        var donor = Daemon(project);
        var before = Terminal("p1", "pwsh", 4242, os);
        before.LaunchCwd = start;
        donor.SeedProcessForTest(before);
        before.OnOscForTest(Osc7(project));
        Assert.Equal(project, donor.CurrentCwdOf(before));

        var handed = JsonSerializer.Deserialize<HandedProcess>(
            JsonSerializer.Serialize(donor.DescribeForHandover(before, 0, 1, screen: null), HandoverManifest.Json), HandoverManifest.Json)!;
        Assert.Equal(project, handed.ReportedCwd);

        var adopter = Daemon(project);
        var after = Terminal("p1", "pwsh", 4242, os);
        after.LaunchCwd = handed.LaunchCwd;
        adopter.AdoptHandedOver(after, handed);

        Assert.Equal(project, adopter.CurrentCwdOf(after));
        Assert.Equal(("k", "the-project"), adopter.ProjectOf(after));
        // And a split opened from it after the upgrade starts there too.
        Assert.Equal(project, adopter.BesideCwd("p1"));
        // A second upgrade hands it on again.
        Assert.Equal(project, adopter.DescribeForHandover(after, 0, 1, screen: null).ReportedCwd);
    }

    [Fact]
    public void AReportTheShellMadeSinceTheAdoption_IsNotOverwrittenByTheHandedOne()
    {
        var now = Dir("now");
        var p = Terminal("p2", "pwsh", 4243, new TableCwd([]));
        p.OnOscForTest(Osc7(now));
        p.RestoreReportedCwd(Dir("before"), "localhost");
        Assert.Equal(now, p.ReportedCwd?.Path);
    }

    [Fact]
    public void ADonorThatHandsNoReport_LeavesTheAdopterOnTheOsAnswer()
    {
        var shell = Dir("shell");
        var p = Terminal("p3", "bash", 4244, new TableCwd(new() { [4244] = shell }));
        p.RestoreReportedCwd(null, null);
        Assert.Null(p.ReportedCwd);
        Assert.Equal(shell, p.LiveCwd());
    }

    // ---- where a terminal's work is: what a restart starts in -------------------------------------------------

    [Fact]
    public void AShellWithClaudeInside_WorksWhereThatClaudeRuns()
    {
        // `cd ~/proj && claude --continue` typed into a shell started in ~: claude's conversations are filed under
        // ~/proj, and the restarted shell must come back there for `claude --resume` (or `agy --continue`) to find it.
        var home = Dir("home");
        var proj = Dir("proj");
        var table = new List<AgentProcessDetector.ProcInfo>
        {
            new(5000, 1, "bash", []),
            new(5001, 5000, "claude", ["--continue"]),
        };
        var os = new TableCwd(new() { [5000] = home, [5001] = proj });
        var shell = Terminal("s1", "bash", 5000, os, table);
        shell.LaunchCwd = home;
        var daemon = Daemon();
        daemon.SeedProcessForTest(shell);
        shell.CurrentActivity(DateTime.UtcNow);   // the poll that finds the agent under the shell
        Assert.Equal("claude", shell.DetectedAgent);

        Assert.Equal(proj, daemon.WorkCwdOf(shell));
    }

    [Fact]
    public void AShellThatMoved_WorksWhereItIsNow_NotWhereItStarted()
    {
        var start = Dir("start");
        var moved = Dir("moved");
        var shell = Terminal("s2", "bash", 5100, new TableCwd(new() { [5100] = moved }));
        shell.LaunchCwd = start;
        var daemon = Daemon();
        daemon.SeedProcessForTest(shell);
        Assert.Equal(moved, daemon.WorkCwdOf(shell));
    }

    [Fact]
    public void AnAgentSpawnedAsTheProgram_WorksWhereItWasStarted()
    {
        // A `claude -c` tile: its conversation is filed under the directory it started in, whatever a tool it runs is
        // doing in another one.
        var start = Dir("start");
        var tool = Dir("tool");
        var claude = Terminal("c1", "claude", 5200, new TableCwd(new() { [5200] = tool }), null, "-c");
        claude.LaunchCwd = start;
        var daemon = Daemon();
        daemon.SeedProcessForTest(claude);
        Assert.Equal(start, daemon.WorkCwdOf(claude));
    }

    [Theory]
    // spawned as agent: launch, else live, else pane
    [InlineData(true, "/a", "/live", "/launch", "/pane", "/launch")]
    [InlineData(true, null, "/live", null, "/pane", "/live")]
    [InlineData(true, null, null, null, "/pane", "/pane")]
    // anything else: the agent inside, else live, else launch, else pane
    [InlineData(false, "/a", "/live", "/launch", "/pane", "/a")]
    [InlineData(false, null, "/live", "/launch", "/pane", "/live")]
    [InlineData(false, "", "", "/launch", "/pane", "/launch")]
    [InlineData(false, null, null, null, "/pane", "/pane")]
    [InlineData(false, null, null, null, null, null)]
    public void WorkCwd_TheRule(bool spawnedAsAgent, string? agent, string? live, string? launch, string? pane, string? expected) =>
        Assert.Equal(expected, WorkCwd.Of(spawnedAsAgent, agent, live, launch, pane));

    // ---- the restart: the ledger keeps the place, the spawn starts there ---------------------------------------

    [Fact]
    public void TheLedger_KeepsWhereTheWorkWas_ForTheNextDaemon()
    {
        var path = Path.Combine(_dir, ShutdownLedger.FileName);
        var cwd = Dir("proj");
        new ShutdownLedger(path, "old") { AutoRestart = true }.Record(ShutdownPlanner.ActionReplace,
            [new LedgerTerminal("p-1", ActivityClassifier.Working, "claude", "bash") { Cwd = cwd }]);

        var next = new ShutdownLedger(path, "new") { AutoRestart = true };
        Assert.Equal(cwd, next.Peek("p-1")?.Cwd);
        // The window is told too: its Restart need not ask where to run a terminal the daemon can place.
        var wire = JsonRpcProtocol.SerializeValue(next.Wire(["p-1"]));
        Assert.Contains("\"cwd\":" + JsonSerializer.Serialize(cwd), wire);
        Assert.Equal(cwd, next.Take("p-1")?.Cwd);
    }

    [Fact]
    public void ARecordWithoutAPlace_SaysNone()
    {
        var path = Path.Combine(_dir, ShutdownLedger.FileName);
        new ShutdownLedger(path, "old").Record(ShutdownPlanner.ActionReplace,
            [new LedgerTerminal("p-2", ActivityClassifier.Idle, null, "bash") { Cwd = "bad\npath" }]);
        Assert.Null(new ShutdownLedger(path, "new").Peek("p-2")?.Cwd);
        Assert.DoesNotContain("cwd", JsonRpcProtocol.SerializeValue(new ShutdownLedger(path, "new").Wire(["p-2"])));
    }

    [Fact]
    public void ARestart_StartsWhereTheWorkWas_ThenBesideItsSource_ElseTheCallersCwd()
    {
        var recorded = Dir("recorded");
        var beside = Dir("beside");
        var gone = Path.Combine(_dir, "deleted-worktree");

        Assert.Equal(recorded, WorkCwd.ForSpawn(recorded, beside));
        Assert.Equal(beside, WorkCwd.ForSpawn(null, beside));
        // A directory that is gone (a removed worktree) is not a place to start: the caller's cwd decides.
        Assert.Equal(beside, WorkCwd.ForSpawn(gone, beside));
        Assert.Null(WorkCwd.ForSpawn(gone, null));
        Assert.Null(WorkCwd.ForSpawn("relative/dir", null));
        Assert.Null(WorkCwd.ForSpawn(null, null));
    }

    [Fact]
    public void BesideCwd_OnlyNamesALiveTerminalOfThisDaemon()
    {
        var where = Dir("where");
        var daemon = Daemon();
        daemon.SeedProcessForTest(Terminal("t1", "bash", 5300, new TableCwd(new() { [5300] = where })));
        Assert.Equal(where, daemon.BesideCwd("t1"));
        Assert.Null(daemon.BesideCwd("not-here"));
        Assert.Null(daemon.BesideCwd(null));
        Assert.Null(daemon.BesideCwd(new string('x', 65)));
    }
}
