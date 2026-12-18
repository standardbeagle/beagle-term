using System.Text;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.ActivityPush;

/// <summary>
/// The daemon walks the host's process table once a second to find the agents under its terminals. It used to read
/// every process's stat AND cmdline on every walk; now a command line is read once per program (same pid, start time
/// and comm) and re-read only after <see cref="AgentProcessDetector.CmdlineMaxAge"/>. Counted on a fixture tree and a
/// fake clock, never timed.
/// </summary>
public sealed class ProcTableReaderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("proc-fixture-").FullName;
    private long _nowMs = 1_000_000;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private void Proc(int pid, int ppid, string comm, long start, params string[] argv)
    {
        var dir = Path.Combine(_root, pid.ToString());
        Directory.CreateDirectory(dir);
        // Fields 3..22: state ppid pgrp session tty tpgid flags minflt cminflt majflt cmajflt utime stime cutime cstime
        // priority nice threads itrealvalue starttime.
        File.WriteAllText(Path.Combine(dir, "stat"),
            $"{pid} ({comm}) S {ppid} {pid} {pid} 0 -1 4194560 100 0 0 0 7 3 2 1 20 0 1 0 {start} 1000 200 18446744073709551615 0 0\n");
        File.WriteAllText(Path.Combine(dir, "cmdline"), string.Join('\0', argv) + (argv.Length > 0 ? "\0" : ""));
    }

    private AgentProcessDetector.ProcTableReader Reader() => new(_root, () => _nowMs);

    [Fact]
    public void AWalk_ReadsNameArgsParentAndCpu_AsBefore()
    {
        Proc(10, 1, "bash", 500, "/bin/bash");
        Proc(11, 10, "node", 600, "node", "--no-warnings", "/opt/lib/codex.js");
        Proc(12, 10, "kworker/0:1", 700); // a kernel thread: no cmdline, named by comm

        var table = Reader().Walk().OrderBy(p => p.Pid).ToList();

        Assert.Equal([10, 11, 12], table.Select(p => p.Pid));
        Assert.Equal("node", table[1].Name);
        Assert.Equal(["--no-warnings", "/opt/lib/codex.js"], table[1].Args);
        Assert.Equal(10, table[1].ParentPid);
        Assert.Equal(13, table[1].CpuTicks);
        Assert.Equal("kworker/0:1", table[2].Name);
        Assert.Equal("codex", AgentProcessDetector.Find(10, table));
    }

    [Fact]
    public void AnUnchangedProcess_HasItsCmdlineReadOnce_AcrossManyWalks()
    {
        Proc(10, 1, "bash", 500, "/bin/bash");
        Proc(11, 10, "claude", 600, "claude", "--continue");
        var reader = Reader();

        // One walk a second, for less than CmdlineMaxAge.
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(2, reader.Walk().Count);
            _nowMs += 1000;
        }

        Assert.Equal(2, reader.CmdlinesRead);
    }

    [Fact]
    public void AnExec_ARestartedPid_OrAnAgedEntry_IsReadAgain()
    {
        Proc(11, 10, "bash", 600, "bash");
        var reader = Reader();
        reader.Walk();

        Proc(11, 10, "claude", 600, "claude");          // exec: same pid and start, new comm
        Assert.Equal("claude", reader.Walk().Single().Name);
        Proc(11, 10, "claude", 900, "claude", "-c");    // the pid reused by a new process
        Assert.Equal(["-c"], reader.Walk().Single().Args);
        Assert.Equal(3, reader.CmdlinesRead);

        _nowMs += (long)AgentProcessDetector.CmdlineMaxAge.TotalMilliseconds;
        reader.Walk();
        Assert.Equal(4, reader.CmdlinesRead);
    }

    [Fact]
    public void AProcessThatHasGone_IsForgotten()
    {
        Proc(10, 1, "bash", 500, "bash");
        Proc(11, 10, "sleep", 600, "sleep", "5");
        var reader = Reader();
        reader.Walk();
        Assert.Equal(2, reader.Remembered);

        Directory.Delete(Path.Combine(_root, "11"), recursive: true);
        reader.Walk();

        Assert.Equal(1, reader.Remembered);
    }

    [Theory]
    [InlineData("42 (a) b) c) S 7 1 1 0 -1 0 0 0 0 0 1 2 3 4 20 0 1 0 999 0", 7, 10, 999)]
    [InlineData("42 (x) R 3 1 1 0 -1 0 0 0 0 0 1 2", 3, -1, -1)]
    public void ParseStat_CutsCommAtTheLastParen(string line, int ppid, long cpu, long start)
    {
        var st = AgentProcessDetector.ParseStat(Encoding.UTF8.GetBytes(line));
        Assert.NotNull(st);
        Assert.Equal(ppid, st!.Value.ParentPid);
        Assert.Equal(cpu, st.Value.Cpu);
        Assert.Equal(start, st.Value.Start);
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("42 (x")]
    public void ParseStat_RejectsWhatIsNotAStatLine(string line) =>
        Assert.Null(AgentProcessDetector.ParseStat(Encoding.UTF8.GetBytes(line)));
}
