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
    private const int FirstEnvironBytes = 16 * 1024, MaxEnvironBytes = 256 * 1024;
    private readonly string _proc;
    private readonly Func<IReadOnlyList<AgentProcessDetector.ProcInfo>> _snapshot;
    private bool _noPidfd;

    private LinuxLeftoverHost(string proc, Func<IReadOnlyList<AgentProcessDetector.ProcInfo>> snapshot)
    {
        _proc = proc;
        _snapshot = snapshot;
    }

    /// <param name="snapshot">The process table; the daemon's shared one by default (a test passes its own read).</param>
    public static LinuxLeftoverHost? Create(string proc = "/proc", Func<IReadOnlyList<AgentProcessDetector.ProcInfo>>? snapshot = null) =>
        OperatingSystem.IsLinux() && Directory.Exists(proc) ? new LinuxLeftoverHost(proc, snapshot ?? AgentProcessDetector.SharedSnapshot) : null;

    public uint Uid => geteuid();

    public string? OwnCgroup => ReadCgroup(Path.Combine(_proc, "self"));

    public IReadOnlyList<AgentProcessDetector.ProcInfo> Snapshot() => _snapshot();

    public ProcFacts? Read(AgentProcessDetector.ProcInfo info)
    {
        var dir = Path.Combine(_proc, info.Pid.ToString(CultureInfo.InvariantCulture));
        try
        {
            var stat = File.ReadAllText(Path.Combine(dir, "stat"));
            if (ParseStartTicks(stat) is not { } start) return null;
            var uid = ReadUid(dir);
            if (uid is null) return null;
            var env = uid == Uid ? ReadEnv(dir) : null;
            return new ProcFacts(info.Pid, info.ParentPid, uid.Value, start, info.Name, info.Args,
                ReadCgroup(dir), env ?? new Dictionary<string, string>(), ParseSession(stat) ?? 0, EnvReadable: env is not null);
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

    /// <summary>Field 6 of <c>stat</c>, the session id. Pure parse.</summary>
    internal static int? ParseSession(string stat)
    {
        var close = stat.LastIndexOf(')');
        if (close < 0) return null;
        var f = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // After the name: [0]=state [1]=ppid [2]=pgrp [3]=session.
        return f.Length > 3 && int.TryParse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sid) ? sid : null;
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

    private static uint? ReadUid(string dir)
    {
        foreach (var line in File.ReadLines(Path.Combine(dir, "status")))
            if (line.StartsWith("Uid:", StringComparison.Ordinal))
            {
                var f = line[4..].Split('\t', ' ', StringSplitOptions.RemoveEmptyEntries);
                return f.Length > 0 && uint.TryParse(f[0], out var uid) ? uid : null;
            }
        return null;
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

    [DllImport("libc", SetLastError = true)] private static extern uint geteuid();
    [DllImport("libc", SetLastError = true)] private static extern long syscall(long number, int a, int b);
    [DllImport("libc", SetLastError = true)] private static extern long syscall(long number, int a, int b, IntPtr c, int d);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int kill(int pid, int sig);
}
