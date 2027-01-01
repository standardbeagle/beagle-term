using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace BeagleTerm.SessionServer.Leftovers;

/// <summary>
/// The real host for <see cref="LeftoverWatch"/> on Linux (and WSL): the shared process table, then per NEW process
/// <c>/proc/&lt;pid&gt;/status</c> (uid), <c>stat</c> (start time), <c>environ</c> (only <see cref="LeftoverRules.Keys"/>) and
/// <c>cgroup</c>. Another user's process cannot be read and so carries no markers: it is never this daemon's.
///
/// <para>Signals go through a pidfd (<c>pidfd_open</c> + <c>pidfd_send_signal</c>, Linux 5.3+): the fd is opened first and
/// the start time checked after, so the process signalled is the one judged, never a pid reused in between. Without
/// pidfds (older kernels) the start time is checked immediately before a plain <c>kill</c>.</para>
///
/// <para>Elsewhere (Windows, macOS) <see cref="Create"/> answers null and the watch is not started: a Windows process's
/// environment is not readable through a stable API, and its terminals' children end with their job objects.</para>
/// </summary>
internal sealed class LinuxLeftoverHost : ILeftoverHost
{
    private const long SysPidfdSendSignal = 424, SysPidfdOpen = 434;
    private const int OpenReadOnly = 0, OpenWriteOnly = 1, OpenNonBlocking = 0x800, OpenCloseOnExec = 0x80000;
    private const short PollError = 8, PollHangUp = 16;
    private const int FirstEnvironBytes = 16 * 1024, MaxEnvironBytes = 256 * 1024;
    private readonly string _proc;
    private readonly Func<bool, IReadOnlyList<AgentProcessDetector.ProcInfo>> _snapshot;
    private bool _noPidfd;

    private LinuxLeftoverHost(string proc, Func<bool, IReadOnlyList<AgentProcessDetector.ProcInfo>> snapshot)
    {
        _proc = proc;
        _snapshot = snapshot;
    }

    /// <param name="snapshot">The process table; the daemon's shared one by default (a test passes its own read).</param>
    public static LinuxLeftoverHost? Create(string proc = "/proc", Func<IReadOnlyList<AgentProcessDetector.ProcInfo>>? snapshot = null) =>
        OperatingSystem.IsLinux() && Directory.Exists(proc)
            ? new LinuxLeftoverHost(proc, snapshot is not null ? _ => snapshot() : fresh => fresh ? AgentProcessDetector.FreshSnapshot() : AgentProcessDetector.SharedSnapshot())
            : null;

    public uint Uid => geteuid();

    public string? OwnCgroup => ReadCgroup(Path.Combine(_proc, "self"));

    public IReadOnlyList<AgentProcessDetector.ProcInfo> Snapshot(bool fresh = false) => _snapshot(fresh);

    public ProcFacts? Read(AgentProcessDetector.ProcInfo info)
    {
        var dir = Path.Combine(_proc, info.Pid.ToString(CultureInfo.InvariantCulture));
        try
        {
            var stat = File.ReadAllText(Path.Combine(dir, "stat"));
            if (ParseStartTicks(stat) is not { } start) return null;
            if (ReadStatus(dir) is not { } status) return null;
            var uid = status.Uid;
            var env = uid == Uid ? ReadEnv(dir) : null;
            return new ProcFacts(info.Pid, info.ParentPid, uid, start, info.Name, info.Args,
                ReadCgroup(dir), env ?? new Dictionary<string, string>(), ParseStatInt(stat, SessionField) ?? 0, EnvReadable: env is not null,
                HasTty: ParseStatInt(stat, TtyField) is not (null or 0), IgnoresHangup: status.IgnoresHangup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public long RssBytes(int pid)
    {
        try
        {
            var statm = File.ReadAllText(Path.Combine(_proc, pid.ToString(CultureInfo.InvariantCulture), "statm")).Split(' ');
            return statm.Length > 1 && long.TryParse(statm[1], out var pages) ? pages * Environment.SystemPageSize : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    public bool IsAlive(int pid, ulong startTicks)
    {
        try
        {
            var dir = Path.Combine(_proc, pid.ToString(CultureInfo.InvariantCulture));
            // A zombie has exited: only its parent's wait is left, and init reaps an orphan's at once.
            return StartTicks(dir) == startTicks && !IsZombie(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public SignalOutcome Signal(int pid, ulong startTicks, int signal)
    {
        if (pid <= 1) return SignalOutcome.NotSame;
        var dir = Path.Combine(_proc, pid.ToString(CultureInfo.InvariantCulture));
        if (!_noPidfd)
        {
            int fd;
            try { fd = (int)syscall(SysPidfdOpen, pid, 0); }
            catch (EntryPointNotFoundException) { fd = -1; _noPidfd = true; }
            if (fd >= 0)
            {
                try
                {
                    if (StartTicks(dir) != startTicks) return SignalOutcome.NotSame;
                    return syscall(SysPidfdSendSignal, fd, signal, IntPtr.Zero, 0) == 0 ? SignalOutcome.Sent
                        : Marshal.GetLastPInvokeError() == 3 /* ESRCH */ ? SignalOutcome.Gone : SignalOutcome.Failed;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return SignalOutcome.Gone; }
                finally { close(fd); }
            }
            var err = Marshal.GetLastPInvokeError();
            if (err == 3) return SignalOutcome.Gone;
            if (err == 38 /* ENOSYS */) _noPidfd = true;
            else return SignalOutcome.Failed;
        }
        try
        {
            if (StartTicks(dir) != startTicks) return SignalOutcome.NotSame;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return SignalOutcome.Gone; }
        return kill(pid, signal) == 0 ? SignalOutcome.Sent : SignalOutcome.Failed;
    }

    /// <summary>Field 22 of <c>stat</c>, after the last ')' (the name may hold spaces and parentheses). Pure parse.</summary>
    internal static ulong? ParseStartTicks(string stat)
    {
        var close = stat.LastIndexOf(')');
        if (close < 0) return null;
        var f = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // After the name: [0]=state [1]=ppid … [19]=starttime.
        return f.Length > 19 && ulong.TryParse(f[19], NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) ? start : null;
    }

    internal const int SessionField = 6, TtyField = 7;

    /// <summary>A whole-number field of <c>stat</c> by its number in proc(5), from 4 on. Pure parse.</summary>
    internal static int? ParseStatInt(string stat, int field)
    {
        var close = stat.LastIndexOf(')');
        if (close < 0) return null;
        var f = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // After the name: [0] is field 3, the state.
        return f.Length > field - 3 && int.TryParse(f[field - 3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    /// <summary>Only the listed keys of a NUL-separated environment block. Pure.</summary>
    internal static Dictionary<string, string> ParseEnv(ReadOnlySpan<byte> block, IReadOnlyCollection<string> keys)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        while (!block.IsEmpty)
        {
            var end = block.IndexOf((byte)0);
            var entry = end < 0 ? block : block[..end];
            block = end < 0 ? default : block[(end + 1)..];
            var eq = entry.IndexOf((byte)'=');
            if (eq <= 0) continue;
            // Only a wanted entry becomes a string: the rest of an environment is not this daemon's to copy.
            foreach (var key in keys)
            {
                if (!Ascii.Equals(entry[..eq], key)) continue;
                var value = Encoding.UTF8.GetString(entry[(eq + 1)..]);
                env[key] = value.Length <= 256 ? value : value[..256];
                break;
            }
        }
        return env;
    }

    private static ulong? StartTicks(string dir) => ParseStartTicks(File.ReadAllText(Path.Combine(dir, "stat")));

    private static bool IsZombie(string dir)
    {
        var stat = File.ReadAllText(Path.Combine(dir, "stat"));
        var close = stat.LastIndexOf(')');
        return close >= 0 && close + 2 < stat.Length && stat[close + 2] is 'Z' or 'X';
    }

    /// <summary>The user a process runs as, and whether it ignores SIGHUP (bit 0 of <c>SigIgn</c>).</summary>
    private static (uint Uid, bool IgnoresHangup)? ReadStatus(string dir)
    {
        uint? uid = null;
        var ignores = false;
        foreach (var line in File.ReadLines(Path.Combine(dir, "status")))
            if (line.StartsWith("Uid:", StringComparison.Ordinal))
            {
                var f = line[4..].Split('\t', ' ', StringSplitOptions.RemoveEmptyEntries);
                if (f.Length > 0 && uint.TryParse(f[0], out var u)) uid = u;
            }
            else if (line.StartsWith("SigIgn:", StringComparison.Ordinal))
            {
                ignores = ulong.TryParse(line.AsSpan(7).Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var mask) && (mask & 1) != 0;
                break;
            }
        return uid is { } known ? (known, ignores) : null;
    }

    public bool MayBeConnected(IReadOnlyCollection<int> pids)
    {
        foreach (var pid in pids)
        {
            var dir = Path.Combine(_proc, pid.ToString(CultureInfo.InvariantCulture));
            try
            {
                var sockets = new HashSet<string>(StringComparer.Ordinal);
                foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Combine(dir, "fd")))
                    if (new FileInfo(fd).LinkTarget is { } to && to.StartsWith("socket:[", StringComparison.Ordinal)) sockets.Add(to[8..^1]);
                if (sockets.Count == 0) continue;
                // The process's own view: it may be in another network namespace.
                foreach (var table in (string[])["tcp", "tcp6"])
                    if (Path.Combine(dir, "net", table) is var path && File.Exists(path) && EstablishedInodes(File.ReadLines(path)).Any(sockets.Contains))
                        return true;
            }
            catch (UnauthorizedAccessException) { return true; }
            catch (IOException) { } // it is gone, or a descriptor closed while we looked
        }
        return false;
    }

    /// <summary>
    /// Asks the kernel about the pipe itself: opened once more for writing, it polls as an error exactly when no read end is open
    /// anywhere. Looking through every process's descriptors would miss a reader that is non-dumpable or another user's.
    /// </summary>
    public bool OutputIsUnread(int pid)
    {
        var output = Path.Combine(_proc, pid.ToString(CultureInfo.InvariantCulture), "fd", "1");
        try
        {
            // Only an unnamed pipe: a FIFO has a name, by which a reader may still come.
            return PipeOf(output) is not null && Poll(output, OpenWriteOnly) is { } said && (said & PollError) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public Func<int, IReadOnlyCollection<int>?> InputWriters()
    {
        ILookup<string, (int Pid, string Fd)>? ends = null;
        return pid =>
        {
            var input = Path.Combine(_proc, pid.ToString(CultureInfo.InvariantCulture), "fd", "0");
            try
            {
                if (new FileInfo(input).LinkTarget is null) return File.Exists(Path.Combine(_proc, pid.ToString(CultureInfo.InvariantCulture), "stat")) ? [] : null; // closed
                if (PipeOf(input) is not { } pipe) return [];
                if (Poll(input, OpenReadOnly) is not { } said) return null;
                if ((said & PollHangUp) != 0) return [];
                ends ??= PipeEnds();
                var writers = ends[pipe].Where(e => CanWrite(e.Pid, e.Fd)).Select(e => e.Pid).Distinct().ToList();
                // The kernel says that somebody writes: one that cannot be found is not one that may be cut off.
                return writers.Count > 0 ? writers : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        };
    }

    /// <summary>Every open pipe end this user may see, by its pipe.</summary>
    private ILookup<string, (int Pid, string Fd)> PipeEnds()
    {
        var ends = new List<(string Pipe, int Pid, string Fd)>();
        foreach (var dir in Directory.EnumerateDirectories(_proc))
        {
            if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) continue;
            try
            {
                foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Combine(dir, "fd")))
                    if (PipeOf(fd) is { } pipe) ends.Add((pipe, pid, Path.GetFileName(fd)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // gone, or not ours to see
        }
        return ends.ToLookup(e => e.Pipe, e => (e.Pid, e.Fd));
    }

    /// <summary>The access mode is the last two bits of the octal <c>flags:</c> line of <c>fdinfo</c>; 0 is read-only.</summary>
    private bool CanWrite(int pid, string fd)
    {
        try
        {
            var flags = File.ReadLines(Path.Combine(_proc, pid.ToString(CultureInfo.InvariantCulture), "fdinfo", fd))
                .FirstOrDefault(l => l.StartsWith("flags:", StringComparison.Ordinal));
            return flags is null || ((flags[^1] - '0') & 3) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; } // closed meanwhile
    }

    /// <summary>The unnamed pipe a descriptor leads to, or null.</summary>
    private static string? PipeOf(string fd) =>
        new FileInfo(fd).LinkTarget is { } to && to.StartsWith("pipe:[", StringComparison.Ordinal) ? to : null;

    /// <summary>What <c>poll</c> says at once of a pipe end opened for the question; null when it cannot be opened.</summary>
    private static short? Poll(string path, int access)
    {
        var fd = open(path, access | OpenNonBlocking | OpenCloseOnExec);
        if (fd < 0) return null;
        try
        {
            var asked = new PollFd { Fd = fd };
            return poll(ref asked, 1, 0) >= 0 ? asked.Returned : null;
        }
        finally { close(fd); }
    }

    /// <summary>The socket inodes of a <c>/proc/net/tcp</c> table's established connections. Pure parse.</summary>
    internal static IEnumerable<string> EstablishedInodes(IEnumerable<string> table)
    {
        foreach (var line in table)
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // [3] is the state, 01 = established; [9] the inode.
            if (f.Length > 9 && f[3] == "01") yield return f[9];
        }
    }

    private static string? ReadCgroup(string dir)
    {
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(dir, "cgroup")))
                if (line.StartsWith("0::", StringComparison.Ordinal)) return line[3..];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>The listed markers, or null when the environment cannot be read (a non-dumpable process: EACCES).</summary>
    private static Dictionary<string, string>? ReadEnv(string dir)
    {
        try { return ReadEnv(Path.Combine(dir, "environ"), LeftoverRules.Keys); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The listed keys of an <c>environ</c> file's first 256 KB. The buffer is rented and grows only for an environment that
    /// needs it: a new 256 KB array per process was a large object, and the sweeps of a busy host made 89 MB of them a
    /// minute, which stayed until the next full collection. It is wiped before it goes back, as it held a whole environment.
    /// </summary>
    internal static Dictionary<string, string> ReadEnv(string path, IReadOnlyCollection<string> keys)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.None);
        var buf = ArrayPool<byte>.Shared.Rent(FirstEnvironBytes);
        var n = 0;
        try
        {
            int read;
            while (n < MaxEnvironBytes && (read = fs.Read(buf, n, Math.Min(buf.Length, MaxEnvironBytes) - n)) > 0)
            {
                n += read;
                if (n < buf.Length || n >= MaxEnvironBytes) continue;
                var larger = ArrayPool<byte>.Shared.Rent(Math.Min(buf.Length * 2, MaxEnvironBytes));
                buf.AsSpan(0, n).CopyTo(larger);
                Return(buf, n);
                buf = larger;
            }
            return ParseEnv(buf.AsSpan(0, n), keys);
        }
        finally { Return(buf, n); }

        static void Return(byte[] used, int length)
        {
            used.AsSpan(0, Math.Min(length, used.Length)).Clear();
            ArrayPool<byte>.Shared.Return(used);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Asked;
        public short Returned;
    }

    [DllImport("libc", SetLastError = true)] private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int poll(ref PollFd fds, nuint count, int timeoutMs);
    [DllImport("libc", SetLastError = true)] private static extern uint geteuid();
    [DllImport("libc", SetLastError = true)] private static extern long syscall(long number, int a, int b);
    [DllImport("libc", SetLastError = true)] private static extern long syscall(long number, int a, int b, IntPtr c, int d);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int kill(int pid, int sig);
}
