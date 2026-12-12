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
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "bt-proc-cwd-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (Exception) { }
    }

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
            : new ProcessStartInfo("sleep", "60") { WorkingDirectory = dir };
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
