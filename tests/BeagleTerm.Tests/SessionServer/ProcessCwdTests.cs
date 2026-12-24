using System.Diagnostics;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The one seam the daemon asks where a running process is (<see cref="ProcessCwd"/>): what a shell reported first,
/// then the foreground program, then the process itself — whatever the platform reader is.
/// </summary>
public sealed class ProcessCwdTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("proc-cwd");
    private string _root => _temp.Path;

    public void Dispose() => _temp.Dispose();

    /// <summary>A reader that answers from a table, and can be made to throw.</summary>
    private sealed class TableReader(Dictionary<int, string> cwds, int? foregroundChild = null, bool throws = false) : IProcessCwdReader
    {
        public string? CwdOf(int pid) => throws ? throw new UnauthorizedAccessException() : cwds.GetValueOrDefault(pid);
        public int? ForegroundChildOf(int rootPid) => throws ? throw new InvalidOperationException() : foregroundChild;
    }

    private static readonly Func<string, bool> AllExist = _ => true;

    [Fact]
    public void AShellsReport_WinsOverTheProcessDirectory()
    {
        // PowerShell's Set-Location never changes the process's own directory: only the report follows it.
        var reader = new TableReader(new() { [10] = Start });
        var said = new OscSignals.CwdReport(Fixed("repo"), null);
        Assert.Equal(Fixed("repo"), ProcessCwd.Resolve(reader, said, pid: 10, foregroundPid: null, AllExist));
    }

    [Fact]
    public void AReportOfAnotherHost_OrOfNoDirectory_IsNotWhereItIs()
    {
        var reader = new TableReader(new() { [10] = Start });
        // A shell over ssh inside the terminal reports ITS host's path.
        Assert.Equal(Start, ProcessCwd.Resolve(reader, new OscSignals.CwdReport(Fixed("repo"), "some-other-box"), 10, null, AllExist));
        // A path that is no directory here (a stale report, another computer's drive).
        Assert.Equal(Start, ProcessCwd.Resolve(reader, new OscSignals.CwdReport(Fixed("gone"), null), 10, null, _ => false));
        // A relative path names nothing.
        Assert.Equal(Start, ProcessCwd.Resolve(reader, new OscSignals.CwdReport("repo", ""), 10, null, AllExist));
        // localhost is this host.
        Assert.Equal(Fixed("repo"), ProcessCwd.Resolve(reader, new OscSignals.CwdReport(Fixed("repo"), "localhost"), 10, null, AllExist));
    }

    [Fact]
    public void TheForegroundProgram_WinsOverTheShell()
    {
        var reader = new TableReader(new() { [10] = Start, [11] = Fixed("from-tty"), [12] = Fixed("newest-child") }, foregroundChild: 12);
        // The tty's foreground group (Linux) is asked first; the reader's guess (Windows) only when there is none.
        Assert.Equal(Fixed("from-tty"), ProcessCwd.Resolve(reader, null, 10, foregroundPid: 11, AllExist));
        Assert.Equal(Fixed("newest-child"), ProcessCwd.Resolve(reader, null, 10, foregroundPid: null, AllExist));
    }

    [Fact]
    public void AnUnreadableForeground_FallsBackToTheProcess_AndAFailingReaderIsUnknown()
    {
        var reader = new TableReader(new() { [10] = Start }, foregroundChild: 99);
        Assert.Equal(Start, ProcessCwd.Resolve(reader, null, 10, null, AllExist));
        Assert.Null(ProcessCwd.Resolve(new TableReader([], throws: true), null, 10, 11, AllExist));
        Assert.Null(ProcessCwd.Resolve(reader, null, pid: null, foregroundPid: null, AllExist));
    }

    [Fact]
    public void ThisHostsReader_KnowsWhereThisProcessIs()
    {
        // Linux: /proc; Windows: the PEB; macOS: proc_pidinfo. Each reads the test host's own directory.
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())) return;
        var here = Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory);
        var read = ProcessCwd.Platform.CwdOf(Environment.ProcessId);
        Assert.NotNull(read);
        Assert.Equal(here, Path.TrimEndingDirectorySeparator(read!), ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public void ThisHostsReader_KnowsWhereAChildIs()
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())) return;
        var dir = Directory.CreateDirectory(Path.Combine(_root, "child-here")).FullName;
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 >NUL") { WorkingDirectory = dir, CreateNoWindow = true }
            : new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("sleep"), "60") { WorkingDirectory = dir };
        using var child = Process.Start(psi)!;
        try
        {
            var deadline = DateTime.UtcNow + TestTimeouts.Hang;
            string? read = null;
            while (DateTime.UtcNow < deadline && (read = ProcessCwd.Platform.CwdOf(child.Id)) is null) Thread.Sleep(20);
            Assert.NotNull(read);
            // macOS reports /private/var for /var; a temp path's real form is compared.
            Assert.Equal(Real(dir), Real(read!), ignoreCase: OperatingSystem.IsWindows());
        }
        finally
        {
            try { child.Kill(entireProcessTree: true); } catch (Exception) { }
            child.WaitForExit(TestTimeouts.Hang);
        }
    }

    // ---- the Windows reader over memory that changes under it (any host: the walk takes its reads) ----

    private const long Peb = 0x10000, OldBlock = 0x20000, NewBlock = 0x30000, Text = 0x40000;

    /// <summary>A process's memory as the PEB walk sees it: the PEB names a block, the block names a string.</summary>
    private sealed class PebMemory(string directory, int? maximum = null)
    {
        public long Parameters = OldBlock;
        public string Directory = directory;
        /// <summary>Runs after the block's header was read: the moment a starting process moves its parameters.</summary>
        public Action<PebMemory>? AfterHeader;

        public bool Read(nint address, byte[] into)
        {
            Array.Clear(into);
            if (address == Peb + 0x20) BitConverter.TryWriteBytes(into, Parameters);
            else if (address == OldBlock + 0x38 || address == NewBlock + 0x38)
            {
                var length = checked((ushort)(Directory.Length * 2));
                BitConverter.TryWriteBytes(into.AsSpan(0), length);
                BitConverter.TryWriteBytes(into.AsSpan(2), (ushort)(maximum ?? length + 2));
                BitConverter.TryWriteBytes(into.AsSpan(8), Text);
                var after = AfterHeader;
                AfterHeader = null;
                after?.Invoke(this);
            }
            else if (address == Text) System.Text.Encoding.Unicode.GetBytes(Directory).AsSpan(0, into.Length).CopyTo(into);
            else return false;
            return true;
        }

        public string? Cwd() => WindowsProcessCwd.ReadCurrentDirectory(Read, (nint)Peb);
    }

    [Theory]
    [InlineData(@"C:\work\repo\", @"C:\work\repo")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"\\server\share\dir\", @"\\server\share\dir")]
    public void TheWindowsWalk_ReadsASettledProcess(string kept, string expected) =>
        Assert.Equal(expected, new PebMemory(kept).Cwd());

    [Fact]
    public void AParametersBlockMovedDuringTheRead_IsNotKnownYet()
    {
        // Even a string that looks like a folder: it came from a block the process has given up.
        var memory = new PebMemory(@"C:\work\repo\") { AfterHeader = m => m.Parameters = NewBlock };
        Assert.Null(memory.Cwd());
        // Asked again, the settled process answers.
        Assert.Equal(@"C:\work\repo", memory.Cwd());
    }

    [Theory]
    [InlineData("\0\0\0\0\u5917\ub2b6\u0e34\u0100")]  // what a freed block gave
    [InlineData("work\\repo\\")]
    [InlineData("C:\\work\\re")]                        // half replaced
    [InlineData("C:\\work\\\0\0\\")]
    public void WhatIsNoCurrentDirectory_IsNeverReturned(string read) => Assert.Null(new PebMemory(read).Cwd());

    [Fact]
    public void ALengthBeyondItsBuffer_IsNotKnown() => Assert.Null(new PebMemory(@"C:\work\repo\", maximum: 0).Cwd());

    [Fact]
    public void ADeadPid_IsUnknown() => Assert.Null(ProcessCwd.Platform.CwdOf(int.MaxValue - 7));

    private string Start => Path.Combine(_root, "start");

    private string Fixed(string name) => Path.Combine(_root, name);

    private static string Real(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        try { return new DirectoryInfo(trimmed).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? Canonical(trimmed); }
        catch (Exception) { return Canonical(trimmed); }
    }

    private static string Canonical(string path) =>
        OperatingSystem.IsMacOS() && path.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + path : path;
}
