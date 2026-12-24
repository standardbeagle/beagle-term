using System.Diagnostics;
using System.Globalization;
using BeagleTerm.PowerShell.Network;

namespace BeagleTerm.SessionServer.Capabilities.ProjectView;

/// <summary>
/// What a terminal's whole process tree costs on this host — the same reading <c>bctl top</c> takes from
/// <c>/proc</c> (tools/bctl/procstat.go), taken here so the window and the mobile client get it from the daemon:
/// cumulative CPU ticks, resident memory, process count, and the TCP ports its processes listen on. The CPU rate
/// is two readings apart (<see cref="ResourceSampler"/>).
///
/// <para>
/// Linux (and WSL) reads <c>/proc</c>. Windows reads the process table (Toolhelp: pid and parent), each tree member's
/// CPU and memory through <see cref="Process"/>, and the listening ports by owning pid from
/// <c>GetExtendedTcpTable</c> (<see cref="WindowsListeningPorts"/>). Elsewhere (macOS) the root process alone is read
/// through <see cref="Process"/> and no ports are known. Bounded: <see cref="MaxProcesses"/> processes per tree and
/// <see cref="MaxFds"/> descriptors per process are looked at, so a fork bomb cannot make a summary slow.
/// </para>
/// </summary>
internal static class ProcessTreeProbe
{
    internal const int MaxProcesses = 512;
    internal const int MaxFds = 1024;
    internal const int MaxPorts = 16;
    /// <summary>USER_HZ: the kernel reports utime/stime in these on every Linux the daemon ships for.</summary>
    internal const double ClockTicks = 100.0;

    /// <summary>One process as read from <c>/proc/&lt;pid&gt;/stat</c>; <paramref name="Reaped"/> is what its ended children used.</summary>
    internal readonly record struct Stat(int Ppid, ulong Ticks, long RssBytes, ulong Reaped = 0);

    /// <summary>A tree's figures at one moment. <see cref="CpuTime"/> is cumulative.</summary>
    internal sealed record Reading(TimeSpan CpuTime, long RssBytes, int Procs, IReadOnlyList<int> Ports);

    /// <summary>A host snapshot: every process's stat and the listening sockets by inode. Taken once per summary.</summary>
    internal sealed class HostSnapshot
    {
        public required IReadOnlyDictionary<int, Stat> Stats { get; init; }
        public required IReadOnlyDictionary<ulong, int> Listening { get; init; }
        public required Func<int, IEnumerable<ulong>> SocketInodes { get; init; }
        /// <summary>
        /// Listening ports by owning pid, where the host says so directly (Windows). When set, ports are read from it
        /// rather than through <see cref="Listening"/> and <see cref="SocketInodes"/>.
        /// </summary>
        public IReadOnlyDictionary<int, IReadOnlyList<int>>? PortsByPid { get; init; }
        /// <summary>
        /// A tree member's CPU and memory, read per process, where the snapshot's <see cref="Stats"/> carry only the
        /// parent (Windows: Toolhelp has no times). Null keeps <see cref="Stats"/>' own figures.
        /// </summary>
        public Func<int, Stat, Stat>? Measure { get; init; }
    }

    /// <summary>Whether this host has a process table to read: <c>/proc</c>, or the Windows tables.</summary>
    public static bool HasTable => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() && Directory.Exists("/proc");

    /// <summary>Reads this host, or null where neither <c>/proc</c> nor the Windows tables are there.</summary>
    public static HostSnapshot? Snapshot()
    {
        if (OperatingSystem.IsWindows()) return WindowsSnapshot();
        if (!HasTable) return null;
        return new HostSnapshot { Stats = ReadStats(), Listening = ReadListening(), SocketInodes = SocketInodesOf };
    }

    /// <summary><see cref="Snapshot"/> without the listening ports, for a caller that asks about CPU alone (<see cref="CpuOf"/>).</summary>
    public static HostSnapshot? CpuSnapshot()
    {
        if (OperatingSystem.IsWindows()) return WindowsSnapshot(ports: false);
        if (!HasTable) return null;
        return new HostSnapshot { Stats = ReadStats(), Listening = new Dictionary<ulong, int>(), SocketInodes = static _ => [] };
    }

    /// <summary>
    /// The CPU the trees under <paramref name="roots"/> have used so far, with what their ended children used where the host
    /// says it (Linux). Null when it cannot be told: no process table, a root that is gone, or a tree too large to read whole.
    /// </summary>
    public static TimeSpan? CpuOf(IReadOnlyList<int> roots, HostSnapshot? host)
    {
        if (host is null || roots.Count == 0) return null;
        var seen = new HashSet<int>();
        ulong ticks = 0;
        foreach (var root in roots)
        {
            if (!host.Stats.ContainsKey(root)) return null;
            var tree = Tree(root, host.Stats);
            if (tree.Count >= MaxProcesses) return null;
            foreach (var pid in tree)
            {
                if (!seen.Add(pid)) continue;
                var st = host.Measure is { } measure ? measure(pid, host.Stats[pid]) : host.Stats[pid];
                ticks += st.Ticks + st.Reaped;
            }
        }
        return TimeSpan.FromSeconds(ticks / ClockTicks);
    }

    /// <summary>
    /// Windows: every process's parent from Toolhelp (the same snapshot <see cref="AgentProcessDetector"/> takes), the
    /// listening ports by pid, and CPU/memory measured per tree member only (a tree is bounded; the host is not).
    /// </summary>
    private static HostSnapshot? WindowsSnapshot(bool ports = true)
    {
        var stats = new Dictionary<int, Stat>();
        foreach (var p in AgentProcessDetector.WindowsProcesses())
            if (p.Pid > 0) stats[p.Pid] = new Stat(p.ParentPid, 0, 0);
        if (stats.Count == 0) return null;
        return new HostSnapshot
        {
            Stats = stats,
            Listening = new Dictionary<ulong, int>(),
            SocketInodes = static _ => [],
            PortsByPid = (ports ? WindowsListeningPorts.Read() : null) ?? new Dictionary<int, IReadOnlyList<int>>(),
            Measure = MeasureProcess,
        };
    }

    private static Stat MeasureProcess(int pid, Stat parentOnly)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return parentOnly with { Ticks = (ulong)(p.TotalProcessorTime.TotalSeconds * ClockTicks), RssBytes = p.WorkingSet64 };
        }
        catch (Exception) { return parentOnly; /* exited, or another user's */ }
    }

    /// <summary>The tree under <paramref name="rootPid"/> in <paramref name="host"/>, or the root alone without one.</summary>
    public static Reading? Read(int rootPid, HostSnapshot? host)
    {
        if (host is null) return ReadRootOnly(rootPid);
        if (!host.Stats.ContainsKey(rootPid)) return null;
        var tree = Tree(rootPid, host.Stats);
        ulong ticks = 0;
        long rss = 0;
        var ports = new SortedSet<int>();
        foreach (var pid in tree)
        {
            var st = host.Measure is { } measure ? measure(pid, host.Stats[pid]) : host.Stats[pid];
            ticks += st.Ticks;
            rss += st.RssBytes;
            if (host.PortsByPid is { } byPid)
            {
                if (byPid.TryGetValue(pid, out var own))
                    foreach (var port in own)
                        if (ports.Count < MaxPorts) ports.Add(port);
                continue;
            }
            if (ports.Count >= MaxPorts || host.Listening.Count == 0) continue;
            foreach (var inode in host.SocketInodes(pid))
                if (host.Listening.TryGetValue(inode, out var port) && ports.Count < MaxPorts) ports.Add(port);
        }
        return new Reading(TimeSpan.FromSeconds(ticks / ClockTicks), rss, tree.Count, [.. ports]);
    }

    /// <summary>
    /// Where the work in a terminal is: the working directory of its deepest process (an agent, an editor or a server in
    /// a subdirectory), falling back to shallower ones — the rule <c>bctl top</c> and <c>process.resolvePath</c> use.
    /// Null without <c>/proc</c>.
    /// </summary>
    public static string? DeepestCwd(int rootPid, HostSnapshot? host)
    {
        if (host is null || !OperatingSystem.IsLinux() || !host.Stats.ContainsKey(rootPid)) return null;
        var tree = Tree(rootPid, host.Stats);
        for (var i = tree.Count - 1; i >= 0; i--)
        {
            try
            {
                if (new DirectoryInfo($"/proc/{tree[i]}/cwd").ResolveLinkTarget(returnFinalTarget: false)?.FullName is { } cwd) return cwd;
            }
            catch (Exception) { /* exited, or another user's */ }
        }
        return null;
    }

    /// <summary>The root and its descendants, breadth first, bounded. Pure.</summary>
    internal static List<int> Tree(int rootPid, IReadOnlyDictionary<int, Stat> stats)
    {
        var children = new Dictionary<int, List<int>>();
        foreach (var (pid, st) in stats)
        {
            if (!children.TryGetValue(st.Ppid, out var list)) children[st.Ppid] = list = [];
            list.Add(pid);
        }
        var order = new List<int> { rootPid };
        var seen = new HashSet<int> { rootPid };
        for (var i = 0; i < order.Count && order.Count < MaxProcesses; i++)
            if (children.TryGetValue(order[i], out var kids))
                foreach (var kid in kids.Order())
                    if (order.Count < MaxProcesses && seen.Add(kid)) order.Add(kid);
        return order;
    }

    /// <summary>Parses one <c>/proc/&lt;pid&gt;/stat</c> line. Pure.</summary>
    internal static Stat? ParseStat(string text, long pageSize)
    {
        // "pid (comm) state ppid ..." — comm may hold spaces and parens; the fields follow the last ')'.
        var close = text.LastIndexOf(')');
        if (close < 0) return null;
        var f = text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // After the comm: [0]=state [1]=ppid ... [11]=utime [12]=stime [13]=cutime [14]=cstime ... [21]=rss (pages).
        if (f.Length < 22) return null;
        if (!int.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ppid)) return null;
        if (!ulong.TryParse(f[11], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ut)) return null;
        if (!ulong.TryParse(f[12], NumberStyles.Integer, CultureInfo.InvariantCulture, out var st)) return null;
        long.TryParse(f[21], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rssPages);
        ulong.TryParse(f[13], NumberStyles.Integer, CultureInfo.InvariantCulture, out var childUt);
        ulong.TryParse(f[14], NumberStyles.Integer, CultureInfo.InvariantCulture, out var childSt);
        return new Stat(ppid, ut + st, Math.Max(0, rssPages) * pageSize, childUt + childSt);
    }

    /// <summary>Listening TCP sockets by inode, from one <c>/proc/net/tcp</c>-format table. Pure.</summary>
    internal static void ParseListening(string table, Dictionary<ulong, int> into)
    {
        foreach (var line in table.Split('\n'))
        {
            // sl local_address rem_address st tx_queue:rx_queue tr:tm->when retrnsmt uid timeout inode
            var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 10 || p[0] == "sl" || !string.Equals(p[3], "0A", StringComparison.OrdinalIgnoreCase)) continue;
            var colon = p[1].LastIndexOf(':');
            if (colon < 0 || !int.TryParse(p[1][(colon + 1)..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var port)) continue;
            if (ulong.TryParse(p[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out var inode) && inode != 0) into[inode] = port;
        }
    }

    private static Dictionary<int, Stat> ReadStats()
    {
        var map = new Dictionary<int, Stat>();
        var page = Environment.SystemPageSize;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
                try
                {
                    if (ParseStat(File.ReadAllText(Path.Combine(dir, "stat")), page) is { } st) map[pid] = st;
                }
                catch (Exception) { /* exited while we looked */ }
                if (map.Count >= 20_000) break;
            }
        }
        catch (Exception) { /* no /proc */ }
        return map;
    }

    private static Dictionary<ulong, int> ReadListening()
    {
        var map = new Dictionary<ulong, int>();
        // The kernel's own answer for listening sockets; the tables hold every connection of the host.
        if (SockDiag.ListeningTcp() is { } listeners)
        {
            foreach (var l in listeners)
                if (l.Inode != 0) map[l.Inode] = l.Port;
            return map;
        }
        foreach (var file in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
        {
            try { ParseListening(File.ReadAllText(file), map); }
            catch (Exception) { /* no IPv6, or not readable */ }
        }
        return map;
    }

    private static IEnumerable<ulong> SocketInodesOf(int pid)
    {
        var found = new List<ulong>();
        try
        {
            var n = 0;
            foreach (var fd in Directory.EnumerateFileSystemEntries($"/proc/{pid}/fd"))
            {
                if (++n > MaxFds) break;
                string? target;
                try { target = new FileInfo(fd).LinkTarget; }
                catch (Exception) { continue; }
                // "socket:[12345]"
                if (target is { Length: > 9 } t && t.StartsWith("socket:[", StringComparison.Ordinal) && t.EndsWith(']')
                    && ulong.TryParse(t.AsSpan(8, t.Length - 9), NumberStyles.Integer, CultureInfo.InvariantCulture, out var inode))
                    found.Add(inode);
            }
        }
        catch (Exception) { /* another user's process, or it exited */ }
        return found;
    }

    private static Reading? ReadRootOnly(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return new Reading(p.TotalProcessorTime, p.WorkingSet64, 1, []);
        }
        catch (Exception) { return null; }
    }
}

/// <summary>
/// Turns successive tree readings into a CPU rate per terminal (percent of one core, as <c>bctl top</c> shows
/// it), keeping each terminal's previous reading. A terminal read for the first time — or not for longer than
/// <see cref="MaxAge"/> — has no rate yet: the caller may take a second reading shortly after
/// (<see cref="NeedsBaseline"/>) rather than show a rate it did not measure.
/// </summary>
internal sealed class ResourceSampler(TimeProvider? time = null)
{
    internal static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(60);
    internal const int MaxEntries = 2048;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (TimeSpan Cpu, DateTimeOffset At)> _prev = new(StringComparer.Ordinal);

    /// <summary>Whether any of <paramref name="ids"/> has no recent reading to measure a rate against.</summary>
    public bool NeedsBaseline(IEnumerable<string> ids)
    {
        var now = _time.GetUtcNow();
        lock (_gate) return ids.Any(id => !_prev.TryGetValue(id, out var p) || now - p.At > MaxAge);
    }

    /// <summary>Records a reading and returns the rate since the previous one, or null without a usable previous one.</summary>
    public double? Rate(string processId, TimeSpan cpu)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            double? rate = null;
            if (_prev.TryGetValue(processId, out var p) && now - p.At <= MaxAge && now > p.At && cpu >= p.Cpu)
                rate = Math.Round((cpu - p.Cpu).TotalMilliseconds / (now - p.At).TotalMilliseconds * 100, 1);
            if (_prev.Count < MaxEntries || _prev.ContainsKey(processId)) _prev[processId] = (cpu, now);
            return rate;
        }
    }

    /// <summary>Forgets terminals that are gone.</summary>
    public void Retain(IReadOnlySet<string> live)
    {
        lock (_gate)
            foreach (var id in _prev.Keys.Where(k => !live.Contains(k)).ToList())
                _prev.Remove(id);
    }
}
