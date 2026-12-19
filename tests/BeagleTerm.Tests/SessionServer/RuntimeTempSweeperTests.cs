using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using BeagleTerm.SessionServer;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon's startup sweep of the runtime endpoints killed .NET processes leave in the temp
/// directory. The rules are pure and run everywhere; the real <c>statx</c>/<c>/proc</c> host is
/// exercised by <see cref="RuntimeTempSweeperLinuxTests"/>, which skips visibly off Linux.
/// </summary>
public class RuntimeTempSweeperTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 14, 12, 0, 0, TimeSpan.Zero);

    // ---- names ----------------------------------------------------------------------------

    [Theory]
    [InlineData("dotnet-diagnostic-929-2082999-socket", nameof(RuntimeTempKind.DiagnosticSocket), 929, 2082999UL)]
    [InlineData("clr-debug-pipe-929-2082999-in", nameof(RuntimeTempKind.DebugPipe), 929, 2082999UL)]
    [InlineData("clr-debug-pipe-929-2082999-out", nameof(RuntimeTempKind.DebugPipe), 929, 2082999UL)]
    [InlineData("dotnet-diagnostic-12-0-socket", nameof(RuntimeTempKind.DiagnosticSocket), 12, 0UL)]
    public void Parse_KeyedNames_CarryPidAndStartKey(string name, string kind, int pid, ulong key)
    {
        var entry = RuntimeTempSweeper.Parse(name);
        Assert.Equal(new RuntimeTempEntry(name, Enum.Parse<RuntimeTempKind>(kind), pid, key), entry);
    }

    [Theory]
    [InlineData("CoreFxPipe_PSHost.DD7520C4.929.None.pwsh", 929)]
    [InlineData("CoreFxPipe_PSHost.01DB2C3F4A5B6C7D.4242.None.workspace-server", 4242)]
    [InlineData("CoreFxPipe_PSHost.DD7520C4.77.None.my.dotted.name", 77)]
    public void Parse_PowerShellPipe_CarriesPidAndNoKey(string name, int pid)
    {
        var entry = RuntimeTempSweeper.Parse(name);
        Assert.Equal(new RuntimeTempEntry(name, RuntimeTempKind.PowerShellHostPipe, pid, null), entry);
    }

    [Theory]
    [InlineData("dotnet-diagnostic-929-2082999")]          // no -socket
    [InlineData("dotnet-diagnostic-929-socket")]           // no key
    [InlineData("dotnet-diagnostic--2082999-socket")]      // no pid
    [InlineData("dotnet-diagnostic-0-2082999-socket")]     // pid 0
    [InlineData("dotnet-diagnostic-92x-2082999-socket")]
    [InlineData("dotnet-diagnostic-929-20829x9-socket")]
    [InlineData("dotnet-diagnostic-929-2082999-socket.bak")]
    [InlineData("dotnet-diagnostic-929-1-2-socket")]       // extra field
    [InlineData("clr-debug-pipe-929-2082999-both")]
    [InlineData("clr-debug-pipe-929-in")]
    [InlineData("CoreFxPipe_PSHost.DD7520C4.929")]         // no appdomain/name
    [InlineData("CoreFxPipe_PSHost.XYZ.929.None.pwsh")]    // not hex
    [InlineData("CoreFxPipe_PSHost..929.None.pwsh")]
    [InlineData("CoreFxPipe_PSHost.DD7520C4.abc.None.pwsh")]
    [InlineData("CoreFxPipe_SomethingElse.DD7520C4.929.None.pwsh")]
    [InlineData("beagle-term-andy")]
    [InlineData("dotnet-diagnostic-99999999999-1-socket")] // pid overflows int
    public void Parse_RejectsAnythingElse(string name)
    {
        Assert.Null(RuntimeTempSweeper.Parse(name));
    }

    // ---- the decision ---------------------------------------------------------------------

    private static RuntimeTempEntry Keyed(int pid, ulong key) =>
        new($"dotnet-diagnostic-{pid}-{key}-socket", RuntimeTempKind.DiagnosticSocket, pid, key);

    private static RuntimeTempEntry PsHost(int pid) =>
        new($"CoreFxPipe_PSHost.DD7520C4.{pid}.None.pwsh", RuntimeTempKind.PowerShellHostPipe, pid, null);

    [Fact]
    public void Decide_NoProcess_IsStale_ForEveryKind()
    {
        Assert.Equal(RuntimeTempVerdict.NoProcess, RuntimeTempSweeper.Decide(Keyed(5, 100), T0, ProcessStart.Gone, null));
        Assert.Equal(RuntimeTempVerdict.NoProcess, RuntimeTempSweeper.Decide(PsHost(5), T0, ProcessStart.Gone, null));
    }

    [Fact]
    public void Decide_KeyedEntry_IsLiveOnlyWhenTheKeyIsTheLiveProcessStart()
    {
        var live = new ProcessStart(true, 100, T0);
        Assert.Equal(RuntimeTempVerdict.Live, RuntimeTempSweeper.Decide(Keyed(5, 100), T0.AddHours(-3), live, T0));
        // A pid reused after a reboot: alive, but not the process that made the entry. Age is
        // irrelevant — an entry newer than the process is still not its own.
        Assert.Equal(RuntimeTempVerdict.KeyMismatch, RuntimeTempSweeper.Decide(Keyed(5, 99), T0.AddHours(3), live, T0));
    }

    [Fact]
    public void Decide_KeyedEntry_WhoseProcessStartCannotBeRead_IsKept()
    {
        var unreadable = new ProcessStart(true, null, null);
        Assert.Equal(RuntimeTempVerdict.Live, RuntimeTempSweeper.Decide(Keyed(5, 99), T0, unreadable, null));
    }

    [Fact]
    public void Decide_KeyZero_ProvesNothing_AndFallsBackToAge()
    {
        // 0 is the runtime's "could not read my own start time".
        var live = new ProcessStart(true, 100, T0);
        Assert.Equal(RuntimeTempVerdict.Live, RuntimeTempSweeper.Decide(Keyed(5, 0), T0.AddSeconds(1), live, T0));
        Assert.Equal(RuntimeTempVerdict.OlderThanProcess, RuntimeTempSweeper.Decide(Keyed(5, 0), T0.AddMinutes(-10), live, T0));
    }

    [Fact]
    public void Decide_PowerShellPipe_IsStaleOnlyWhenOlderThanTheProcessBeyondSlack()
    {
        var live = new ProcessStart(true, 100, T0);
        Assert.Equal(RuntimeTempVerdict.Live, RuntimeTempSweeper.Decide(PsHost(5), T0.AddSeconds(2), live, T0));
        Assert.Equal(RuntimeTempVerdict.Live,
            RuntimeTempSweeper.Decide(PsHost(5), T0 - RuntimeTempSweeper.Slack + TimeSpan.FromMilliseconds(1), live, T0));
        Assert.Equal(RuntimeTempVerdict.OlderThanProcess,
            RuntimeTempSweeper.Decide(PsHost(5), T0 - RuntimeTempSweeper.Slack - TimeSpan.FromSeconds(1), live, T0));
    }

    [Fact]
    public void Decide_PowerShellPipe_WithNoAnchor_IsKept()
    {
        Assert.Equal(RuntimeTempVerdict.Live,
            RuntimeTempSweeper.Decide(PsHost(5), T0.AddYears(-1), new ProcessStart(true, null, null), null));
    }

    // ---- a sweep over a fake host ---------------------------------------------------------

    private sealed class FakeHost : IRuntimeTempHost
    {
        public const uint Me = 1000;
        public readonly Dictionary<string, RuntimeTempStat> Entries = new(StringComparer.Ordinal);
        public readonly Dictionary<int, ProcessStart> Processes = new();
        public readonly List<string> Deleted = [];
        public readonly HashSet<string> Undeletable = new(StringComparer.Ordinal);
        public readonly List<int> ProcReads = [];
        public Action? OnProcRead;

        public uint EffectiveUid => Me;

        public IEnumerable<string> ListCandidateNames(string directory) => Entries.Keys.ToList();

        public RuntimeTempStat? Stat(string path) =>
            Entries.TryGetValue(Path.GetFileName(path), out var s) ? s : null;

        public ProcessStart ReadProcessStart(int pid)
        {
            ProcReads.Add(pid);
            OnProcRead?.Invoke();
            return Processes.TryGetValue(pid, out var p) ? p : ProcessStart.Gone;
        }

        public bool TryDelete(string path)
        {
            var name = Path.GetFileName(path);
            if (Undeletable.Contains(name)) return false;
            Deleted.Add(name);
            return true;
        }

        public void Add(string name, DateTimeOffset modified, RuntimeTempFileType type = RuntimeTempFileType.Socket, uint uid = Me) =>
            Entries[name] = new RuntimeTempStat(type, uid, modified);
    }

    private const string Dir = "/tmp";
    private const int Self = 4000;

    [Fact]
    public void Sweep_RemovesLeftoversOfDeadAndReusedPids_KeepsLiveOnes()
    {
        var host = new FakeHost();
        // pid 10: gone. Every one of its entries goes.
        host.Add("dotnet-diagnostic-10-500-socket", T0.AddDays(-2));
        host.Add("clr-debug-pipe-10-500-in", T0.AddDays(-2), RuntimeTempFileType.Fifo);
        host.Add("clr-debug-pipe-10-500-out", T0.AddDays(-2), RuntimeTempFileType.Fifo);
        host.Add("CoreFxPipe_PSHost.DD7520C4.10.None.pwsh", T0.AddDays(-2));
        // pid 20: alive and these are its own.
        host.Processes[20] = new ProcessStart(true, 777, T0);
        host.Add("dotnet-diagnostic-20-777-socket", T0);
        host.Add("CoreFxPipe_PSHost.DD7520D0.20.None.pwsh", T0.AddSeconds(3));
        // pid 30: alive, but reused — the entries are from the boot before.
        host.Processes[30] = new ProcessStart(true, 900, T0);
        host.Add("dotnet-diagnostic-30-123-socket", T0.AddDays(-1));
        host.Add("CoreFxPipe_PSHost.DD7520C4.30.None.pwsh", T0.AddDays(-1));

        var result = RuntimeTempSweeper.Sweep(Dir, host, Self);

        Assert.Equal(
            new[]
            {
                "CoreFxPipe_PSHost.DD7520C4.10.None.pwsh", "CoreFxPipe_PSHost.DD7520C4.30.None.pwsh",
                "clr-debug-pipe-10-500-in", "clr-debug-pipe-10-500-out",
                "dotnet-diagnostic-10-500-socket", "dotnet-diagnostic-30-123-socket",
            },
            host.Deleted.Order(StringComparer.Ordinal));
        Assert.Equal(6, result.Removed);
        Assert.Equal(2, result.Live);
        Assert.Equal(8, result.Candidates);
        Assert.False(result.Capped);
        // One /proc read per pid, not per entry.
        Assert.Equal(3, host.ProcReads.Count);
    }

    [Fact]
    public void Sweep_NeverTouchesThisProcess_AnotherUser_ARegularFile_OrASymlink()
    {
        var host = new FakeHost();
        host.Add($"dotnet-diagnostic-{Self}-1-socket", T0.AddDays(-9));                          // ours (pid)
        host.Add("dotnet-diagnostic-11-1-socket", T0.AddDays(-9), uid: 0);                        // root's
        host.Add("dotnet-diagnostic-12-1-socket", T0.AddDays(-9), RuntimeTempFileType.Other);     // regular file
        host.Add("clr-debug-pipe-13-1-in", T0.AddDays(-9), RuntimeTempFileType.Symlink);          // a planted link
        host.Add("some-unrelated-file", T0.AddDays(-9));

        var result = RuntimeTempSweeper.Sweep(Dir, host, Self);

        Assert.Empty(host.Deleted);
        Assert.Equal(4, result.NotOurs);
        Assert.Equal(0, result.Removed);
        // Nothing was even a pid worth asking /proc about.
        Assert.Empty(host.ProcReads);
    }

    /// <summary>
    /// WSL moves <c>btime</c> forward when it resyncs the clock after the host slept, so a live
    /// process's start computed from it can land AFTER the files it made. The PowerShell pipe is
    /// therefore judged against the mtime of the same process's own keyed entry where there is one
    /// — two file times from one clock — and not against the computed start.
    /// </summary>
    [Fact]
    public void Sweep_JudgesThePowerShellPipe_AgainstTheProcessOwnEntry_NotADriftedBootTime()
    {
        var host = new FakeHost();
        var realStart = T0;
        var driftedStart = T0.AddHours(2); // btime moved after a host sleep
        host.Processes[20] = new ProcessStart(true, 777, driftedStart);
        host.Add("dotnet-diagnostic-20-777-socket", realStart);
        host.Add("CoreFxPipe_PSHost.DD7520D0.20.None.pwsh", realStart.AddSeconds(3));

        RuntimeTempSweeper.Sweep(Dir, host, Self);
        Assert.Empty(host.Deleted);

        // Without its own keyed entry the computed start is all there is.
        host.Entries.Clear();
        host.Processes[21] = new ProcessStart(true, 800, T0);
        host.Add("CoreFxPipe_PSHost.DD7520D0.21.None.pwsh", T0.AddMinutes(-30));
        RuntimeTempSweeper.Sweep(Dir, host, Self);
        Assert.Contains("CoreFxPipe_PSHost.DD7520D0.21.None.pwsh", host.Deleted);
    }

    [Fact]
    public void Sweep_StopsAtItsRemovalCap()
    {
        var host = new FakeHost();
        for (var pid = 100; pid < 110; pid++) host.Add($"dotnet-diagnostic-{pid}-1-socket", T0);

        var result = RuntimeTempSweeper.Sweep(Dir, host, Self, maxRemoved: 3);

        Assert.Equal(3, host.Deleted.Count);
        Assert.Equal(3, result.Removed);
        Assert.True(result.Capped);
        Assert.Contains("stopped at its cap", result.Summary);
    }

    [Fact]
    public void Sweep_StopsAtItsTimeBudget()
    {
        var time = new FakeTimeProvider(T0);
        var host = new FakeHost { };
        for (var pid = 100; pid < 110; pid++) host.Add($"dotnet-diagnostic-{pid}-1-socket", T0);
        host.OnProcRead = () => time.Advance(TimeSpan.FromSeconds(1));

        var result = RuntimeTempSweeper.Sweep(Dir, host, Self, time, budget: TimeSpan.FromSeconds(2.5));

        Assert.True(result.Capped);
        Assert.InRange(host.ProcReads.Count, 1, 4);
        Assert.True(result.Removed < 10);
    }

    [Fact]
    public void Sweep_CountsDeletesThatFail_AndCarriesOn()
    {
        var host = new FakeHost();
        host.Add("dotnet-diagnostic-10-1-socket", T0);
        host.Add("dotnet-diagnostic-11-1-socket", T0);
        host.Undeletable.Add("dotnet-diagnostic-10-1-socket");

        var result = RuntimeTempSweeper.Sweep(Dir, host, Self);

        Assert.Equal(new[] { "dotnet-diagnostic-11-1-socket" }, host.Deleted);
        Assert.Equal(1, result.FailedDeletes);
        Assert.Contains("1 could not be removed", result.Summary);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("on", true)]
    [InlineData("off", false)]
    [InlineData(" OFF ", false)]
    public void KillSwitch(string? value, bool enabled) =>
        Assert.Equal(enabled, RuntimeTempSweeper.IsEnabled(value));

    // ---- /proc parsing --------------------------------------------------------------------

    [Fact]
    public void ParseStartTicks_IsField22_CountedAfterTheLastParen()
    {
        // comm may contain spaces and parentheses; field 22 is the 20th after the closing ')'.
        var stat = "929 (my (odd) proc) S 1 929 929 0 -1 4194560 3215 0 0 0 12 3 0 0 20 0 12 0 2082999 " +
                   "270041088 13917 18446744073709551615 1 1 0 0 0 0 0 4096 17642 0 0 0 17 3 0 0 0 0 0";
        Assert.Equal(2082999UL, LinuxRuntimeTempHost.ParseStartTicks(stat));
        Assert.Null(LinuxRuntimeTempHost.ParseStartTicks("929 (truncated) S 1 2"));
        Assert.Null(LinuxRuntimeTempHost.ParseStartTicks("garbage"));
    }

    [Fact]
    public void ParseBootTime_ReadsTheBtimeLine()
    {
        Assert.Equal(1794700000L,
            LinuxRuntimeTempHost.ParseBootTime("cpu  1 2 3\nintr 5\nctxt 9\nbtime 1794700000\nprocesses 77\n"));
        Assert.Null(LinuxRuntimeTempHost.ParseBootTime("cpu 1 2 3\n"));
    }
}

/// <summary>
/// The launch-only debugger switch leaves the daemon's environment at startup, so a PTY shell (and
/// a user's <c>dotnet</c> program under a debugger in it) never inherits it. Sets a process-wide
/// variable, hence the serial collection.
/// </summary>
[Collection("ProcessEnvironment")]
public class DaemonLaunchEnvironmentTests
{
    [Fact]
    public void RemoveFromProcess_TakesOutOnlyTheValueTheLaunchSets()
    {
        var previous = Environment.GetEnvironmentVariable(DaemonLaunchEnvironment.DebuggerVariable);
        try
        {
            Environment.SetEnvironmentVariable(DaemonLaunchEnvironment.DebuggerVariable, "0");
            Assert.True(DaemonLaunchEnvironment.RemoveFromProcess());
            Assert.Null(Environment.GetEnvironmentVariable(DaemonLaunchEnvironment.DebuggerVariable));

            // A host that set it to something else for its own reasons keeps it.
            Environment.SetEnvironmentVariable(DaemonLaunchEnvironment.DebuggerVariable, "1");
            Assert.False(DaemonLaunchEnvironment.RemoveFromProcess());
            Assert.Equal("1", Environment.GetEnvironmentVariable(DaemonLaunchEnvironment.DebuggerVariable));
        }
        finally
        {
            Environment.SetEnvironmentVariable(DaemonLaunchEnvironment.DebuggerVariable, previous);
        }
    }
}

/// <summary>
/// The real host on a real Linux box: <c>statx</c> without following links, ownership, the FIFO /
/// socket type check, and <c>/proc</c> start ticks against a process this test starts and kills.
/// Skips visibly elsewhere.
/// </summary>
public class RuntimeTempSweeperLinuxTests : IDisposable
{
    private readonly string _dir = Path.Combine(FixtureRoot(Path.GetTempPath()), "beagle-sweep-" + Guid.NewGuid().ToString("N")[..8]);

    // A Unix socket's address is sun_path: 108 bytes including the NUL, and bind() fails past it
    // rather than truncating. The sockets below are named like the runtime's
    // (dotnet-diagnostic-<pid>-<start ticks>-socket, at most 53 bytes), so under a nested TMPDIR
    // (fleet-run's, a CI runner's) a fixture directory in the temp directory cannot hold them, and
    // the test failed at its first Socket() for a reason that had nothing to do with the sweeper.
    // The sweeper itself never binds: statx and unlink take a path up to PATH_MAX, which
    // RealHost_SweepsADirectoryLongerThanSunPath proves with a FIFO. So the fixture's ROOT goes
    // where a socket fits: the temp directory when it does, else /tmp — the runtime's own
    // default temp directory, which is what the sweeper sweeps when TMPDIR is unset.
    internal const int SunPathBytes = 108;
    internal const int LongestSocketName = 64;
    private const string FallbackRoot = "/tmp";

    internal static string FixtureRoot(string temp)
    {
        var dir = Path.Combine(temp, "beagle-sweep-01234567");
        return System.Text.Encoding.UTF8.GetByteCount(dir) + 1 + LongestSocketName < SunPathBytes ? temp : FallbackRoot;
    }

    public RuntimeTempSweeperLinuxTests()
    {
        if (OperatingSystem.IsLinux()) Directory.CreateDirectory(_dir);
    }

    // Held open for the test's lifetime: on .NET 10 disposing a bound Unix socket unlinks its
    // file, so a `using` here deleted the very fixture the sweeper was meant to judge.
    private readonly List<Socket> _sockets = [];

    public void Dispose()
    {
        foreach (var s in _sockets) s.Dispose();
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int mkfifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    private string Fifo(string name)
    {
        var path = Path.Combine(_dir, name);
        Assert.Equal(0, mkfifo(path, 0x180 /* 0600 */));
        return path;
    }

    private string Socket(string name)
    {
        var path = Path.Combine(_dir, name);
        var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _sockets.Add(s);
        s.Bind(new UnixDomainSocketEndPoint(path)); // the file stays, as a killed process's does
        return path;
    }

    private static Process StartSleeper()
    {
        var p = Process.Start(new ProcessStartInfo("sleep", "60") { UseShellExecute = false })!;
        return p;
    }

    [SkippableFact]
    public void RealHost_RemovesADeadOrReusedPidsEntries_AndLeavesTheRestAlone()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "statx and /proc are Linux; the rules are covered by RuntimeTempSweeperTests");

        var host = new LinuxRuntimeTempHost();
        using var alive = StartSleeper();
        var dead = StartSleeper();
        try
        {
            var aliveStart = host.ReadProcessStart(alive.Id);
            Assert.True(aliveStart.Exists);
            Assert.NotNull(aliveStart.StartTicks);
            Assert.NotNull(aliveStart.StartedAtUtc);
            Assert.InRange(aliveStart.StartedAtUtc!.Value, DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddMinutes(1));

            var deadPid = dead.Id;
            dead.Kill();
            Assert.True(dead.WaitForExit((int)TestTimeouts.Hang.TotalMilliseconds));
            dead.Dispose();
            Assert.False(host.ReadProcessStart(deadPid).Exists);

            var ticks = aliveStart.StartTicks!.Value;
            var keepLive = Socket($"dotnet-diagnostic-{alive.Id}-{ticks}-socket");
            var keepLivePipe = Fifo($"clr-debug-pipe-{alive.Id}-{ticks}-in");
            var goneDead = Socket($"dotnet-diagnostic-{deadPid}-{ticks}-socket");
            var goneDeadPipe = Fifo($"clr-debug-pipe-{deadPid}-{ticks}-out");
            var goneReused = Socket($"dotnet-diagnostic-{alive.Id}-{ticks + 1}-socket");
            var regular = Path.Combine(_dir, $"dotnet-diagnostic-{deadPid}-1-socket");
            File.WriteAllText(regular, "not a socket");
            var target = Fifo("target-fifo");
            var link = Path.Combine(_dir, $"clr-debug-pipe-{deadPid}-1-in");
            File.CreateSymbolicLink(link, target);

            Assert.Equal(RuntimeTempFileType.Socket, host.Stat(keepLive)!.Value.Type);
            Assert.Equal(RuntimeTempFileType.Fifo, host.Stat(keepLivePipe)!.Value.Type);
            Assert.Equal(RuntimeTempFileType.Symlink, host.Stat(link)!.Value.Type);
            Assert.Equal(RuntimeTempFileType.Other, host.Stat(regular)!.Value.Type);
            Assert.Equal(host.EffectiveUid, host.Stat(keepLive)!.Value.Uid);

            var result = RuntimeTempSweeper.Sweep(_dir, host, Environment.ProcessId);

            Assert.True(Path.Exists(keepLive));
            Assert.True(Path.Exists(keepLivePipe));
            Assert.False(Path.Exists(goneDead));
            Assert.False(Path.Exists(goneDeadPipe));
            Assert.False(Path.Exists(goneReused));
            Assert.True(File.Exists(regular));
            Assert.Equal(target, new FileInfo(link).LinkTarget); // the link itself is untouched...
            Assert.True(Path.Exists(target));                     // ...and so is what it points at
            Assert.Equal(3, result.Removed);
            Assert.Equal(2, result.Live);
        }
        finally
        {
            try { alive.Kill(); alive.WaitForExit(10_000); } catch { /* already gone */ }
        }
    }

    [Fact]
    public void FixtureRoot_HoldsTheLongestSocketName_HoweverLongTheTempDirectoryIs()
    {
        var nested = "/tmp/fr.Ab12Cd/t/" + new string('n', 120);
        Assert.Equal("/tmp", FixtureRoot(nested));
        Assert.Equal("/tmp/fr.Ab12Cd/t", FixtureRoot("/tmp/fr.Ab12Cd/t"));
        foreach (var temp in new[] { nested, "/tmp/fr.Ab12Cd/t", "/tmp" })
        {
            var socket = Path.Combine(FixtureRoot(temp), "beagle-sweep-01234567", new string('s', LongestSocketName));
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(socket) < SunPathBytes, socket);
        }
        // The longest name this class binds: a 7-digit pid (pid_max is 2^22) and a 20-digit key.
        Assert.True($"dotnet-diagnostic-{4194304}-{ulong.MaxValue}-socket".Length <= LongestSocketName);
    }

    /// <summary>
    /// The sweeper does not share the fixture's limit: it never binds, and <c>statx</c> / <c>unlink</c>
    /// take any path up to PATH_MAX. A directory longer than sun_path (which a nested TMPDIR is) is
    /// swept like any other — with a FIFO, the endpoint kind that can be made at any path length.
    /// </summary>
    [SkippableFact]
    public void RealHost_SweepsADirectoryLongerThanSunPath()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "statx and /proc are Linux; the rules are covered by RuntimeTempSweeperTests");

        var deep = Path.Combine(_dir, new string('d', 60), new string('e', 60));
        Directory.CreateDirectory(deep);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(deep) > SunPathBytes);

        var host = new LinuxRuntimeTempHost();
        var dead = StartSleeper();
        var deadPid = dead.Id;
        dead.Kill();
        Assert.True(dead.WaitForExit((int)TestTimeouts.Hang.TotalMilliseconds));
        dead.Dispose();
        Assert.False(host.ReadProcessStart(deadPid).Exists);

        var self = host.ReadProcessStart(Environment.ProcessId);
        var stale = Path.Combine(deep, $"clr-debug-pipe-{deadPid}-1-out");
        var own = Path.Combine(deep, $"clr-debug-pipe-{Environment.ProcessId}-{self.StartTicks}-in");
        Assert.Equal(0, mkfifo(stale, 0x180));
        Assert.Equal(0, mkfifo(own, 0x180));
        Assert.Equal(RuntimeTempFileType.Fifo, host.Stat(stale)!.Value.Type);

        var result = RuntimeTempSweeper.Sweep(deep, host, Environment.ProcessId);

        Assert.False(Path.Exists(stale));
        Assert.True(Path.Exists(own));
        Assert.Equal(1, result.Removed);
        Assert.Equal(0, result.FailedDeletes);
    }

    [SkippableFact]
    public void RealHost_ListsOnlyRuntimeNames()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the real host is Linux-only");
        Socket("dotnet-diagnostic-1-1-socket");
        File.WriteAllText(Path.Combine(_dir, "unrelated"), "x");
        Directory.CreateDirectory(Path.Combine(_dir, "clr-debug-pipe-1-1-in")); // a directory with the name

        var names = new LinuxRuntimeTempHost().ListCandidateNames(_dir).ToList();

        Assert.Equal(new[] { "dotnet-diagnostic-1-1-socket" }, names);
    }
}
