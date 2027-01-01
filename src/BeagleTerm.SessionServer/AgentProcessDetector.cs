using System.Runtime.InteropServices;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Finds an agent CLI running under a terminal's shell. <see cref="ActivityClassifier"/> is keyed by the
/// program a pane was SPAWNED with, which for an ordinary pane is the shell — so a bare <c>claude</c> or
/// <c>codex</c> typed at the prompt was invisible to it. This walks the shell's descendants and says which
/// agent, if any, is running, and the classifier then treats the pane as that agent.
///
/// <para>
/// The walk is by name only (executable, or a script argument for an interpreter-hosted CLI such as
/// <c>node …/codex.js</c>); nothing about the screen decides it. A pane with no agent below its shell
/// answers null and stays Unknown, exactly as before.
/// </para>
/// </summary>
internal static class AgentProcessDetector
{
    /// <param name="CpuTicks">User plus system CPU time so far, its reaped children's included, in clock ticks; -1 where it is
    /// not read (Windows).</param>
    /// <param name="Host">The executable it really runs, for a process whose name other programs have too
    /// (<see cref="AgentCatalog.Agent.SharesName"/>); null where that is not read or not known.</param>
    internal sealed record ProcInfo(int Pid, int ParentPid, string Name, IReadOnlyList<string> Args, long CpuTicks = -1, string? Host = null);

    /// <summary>What the agents with a shared name run on: a program of that name which is its own executable, or a Python script, is another one.</summary>
    private static readonly HashSet<string> NodeHosts = new(StringComparer.OrdinalIgnoreCase) { "node", "bun", "deno" };

    private static readonly HashSet<string> Interpreters = new(StringComparer.OrdinalIgnoreCase)
        { "node", "bun", "deno", "python", "python3", "npx", "dotnet" };

    /// <summary>The agent running under <paramref name="rootPid"/> (the root itself included), or null.</summary>
    internal static string? Find(int rootPid, IReadOnlyList<ProcInfo> processes) =>
        FindProcess(rootPid, processes) is { } found ? Match(found) : null;

    /// <summary>
    /// The pid of the terminal's agent when <paramref name="asker"/> is that agent or a shell it ran a command in
    /// (<c>bash -c "bctl …"</c>), else null: a program the agent started acts for itself.
    /// </summary>
    internal static int? AgentAsking(int rootPid, int asker, IReadOnlyList<ProcInfo> processes)
    {
        if (FindProcess(rootPid, processes)?.Pid is not { } agent) return null;
        var pid = asker;
        for (var i = 0; i < 16; i++)
        {
            if (pid == agent) return agent;
            if (processes.FirstOrDefault(p => p.Pid == pid) is not { } at || !Shells.Contains(Normalise(at.Name))) return null;
            pid = at.ParentPid;
        }
        return null;
    }

    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
        { "sh", "bash", "dash", "zsh", "fish", "ksh", "ash", "busybox", "cmd", "powershell", "pwsh" };

    /// <summary>The process <see cref="Find"/> names: the agent nearest the shell.</summary>
    internal static ProcInfo? FindProcess(int rootPid, IReadOnlyList<ProcInfo> processes)
    {
        if (rootPid <= 0) return null;
        var (_, byPid, byParent) = IndexOf(processes);

        // Breadth first, so the agent nearest the shell wins over something it spawned. Bounded: a
        // process table is a tree, but a pid reuse race can make it cyclic in a snapshot.
        var seen = new HashSet<int> { rootPid };
        var queue = new Queue<int>();
        queue.Enqueue(rootPid);
        while (queue.Count > 0 && seen.Count < 4096)
        {
            var pid = queue.Dequeue();
            if (byPid.TryGetValue(pid, out var info) && Match(info) is not null) return info;
            foreach (var child in byParent[pid])
                if (seen.Add(child.Pid)) queue.Enqueue(child.Pid);
        }
        return null;
    }

    private sealed record TableIndex(IReadOnlyList<ProcInfo> Of, Dictionary<int, ProcInfo> ByPid, ILookup<int, ProcInfo> ByParent);

    /// <summary>The shared snapshot's index: built once for all the terminals that ask about it, dropped with it.</summary>
    private static TableIndex? s_sharedIndex;

    private static TableIndex IndexOf(IReadOnlyList<ProcInfo> processes)
    {
        if (Volatile.Read(ref s_sharedIndex) is { } known && ReferenceEquals(known.Of, processes)) return known;
        var index = BuildIndex(processes);
        // Only the shared table is asked about again; any other list is indexed for the one question.
        if (ReferenceEquals(processes, Volatile.Read(ref s_shared))) Volatile.Write(ref s_sharedIndex, index);
        return index;
    }

    /// <summary>A table by pid, and by parent: built once for the shared one.</summary>
    internal static (IReadOnlyDictionary<int, ProcInfo> ByPid, ILookup<int, ProcInfo> ChildrenOf) Tree(IReadOnlyList<ProcInfo> processes)
    {
        var index = IndexOf(processes);
        return (index.ByPid, index.ByParent);
    }

    private static TableIndex BuildIndex(IReadOnlyList<ProcInfo> processes)
    {
        var byPid = new Dictionary<int, ProcInfo>(processes.Count);
        foreach (var p in processes) byPid[p.Pid] = p;
        return new TableIndex(processes, byPid, processes.ToLookup(p => p.ParentPid));
    }

    internal static string? Match(ProcInfo p)
    {
        var name = Normalise(p.Name);
        if (AgentCatalog.Find(name) is { } agent && (!agent.SharesName || p.Host is not null && NodeHosts.Contains(Normalise(p.Host)))) return agent.Program;
        // Cursor's launcher starts a node of its own under the name it was called by, which may be just "agent".
        if (name == "agent") return p.Args.Take(4).Any(a => a.Replace('\\', '/').Contains("/cursor-agent/", StringComparison.Ordinal)) ? "cursor-agent" : null;
        if (!Interpreters.Contains(name)) return null;
        foreach (var arg in p.Args.Take(4))
        {
            if (arg.StartsWith('-')) continue;
            // `node …/bin/pi` is the agent's own link; `node pi.js` is anybody's script.
            if (AgentCatalog.Find(Normalise(arg)) is { } script
                && (!script.SharesName || NodeHosts.Contains(name) && arg.Contains('/') && !Path.HasExtension(arg))) return script.Program;
            if (OfPackagePath(arg) is { } packaged) return packaged.Program;
        }
        return null;
    }

    /// <summary>The agent whose installed package holds this script: <c>…/node_modules/@scope/name/dist/cli.js</c>.</summary>
    private static AgentCatalog.Agent? OfPackagePath(string script)
    {
        var parts = script.Replace('\\', '/').Split('/');
        var at = Array.LastIndexOf(parts, "node_modules");
        return at < 0 ? null : AgentCatalog.OfPackage(parts[(at + 1)..Math.Min(parts.Length, at + 3)]);
    }

    /// <summary>The program a process runs, by the kernel's link; null when it may not be read or the process has gone.</summary>
    private static string? HostOf(string root, int pid)
    {
        try { return File.ResolveLinkTarget(Path.Combine(root, pid.ToString(System.Globalization.CultureInfo.InvariantCulture), "exe"), returnFinalTarget: false)?.FullName; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string Normalise(string path) =>
        Path.GetFileNameWithoutExtension(path.Replace('\\', '/').TrimEnd('/')).ToLowerInvariant();

    /// <summary>
    /// The CPU time used so far by every process under <paramref name="rootPid"/> that is not the root itself and not an
    /// agent CLI (<see cref="Match"/>) — the tools and builds the terminal's program runs. Null when the table carries
    /// no CPU times (<see cref="ProcInfo.CpuTicks"/> -1) or the root is not in it. What <see cref="ActivityQuiet"/> reads
    /// to tell a terminal that is waiting on a busy build from one that is stuck.
    /// </summary>
    internal static long? DescendantCpu(int rootPid, IReadOnlyList<ProcInfo> processes)
    {
        if (rootPid <= 0) return null;
        var (_, byPid, byParent) = IndexOf(processes);
        if (!byPid.ContainsKey(rootPid)) return null;
        var seen = new HashSet<int> { rootPid };
        var queue = new Queue<int>();
        queue.Enqueue(rootPid);
        long total = 0;
        var any = false;
        while (queue.Count > 0 && seen.Count < 4096)
        {
            var pid = queue.Dequeue();
            foreach (var child in byParent[pid])
            {
                if (!seen.Add(child.Pid)) continue;
                queue.Enqueue(child.Pid);
                if (child.CpuTicks < 0) return null;
                if (Match(child) is not null) continue;
                total += child.CpuTicks;
                any = true;
            }
        }
        return any ? total : 0;
    }

    // ---- the live process table -----------------------------------------------------------

    private static readonly object s_sharedLock = new();
    private static IReadOnlyList<ProcInfo> s_shared = [];
    private static long s_sharedAtMs = long.MinValue / 2;

    /// <summary>How long one snapshot of the process table serves every terminal that asks.</summary>
    internal static readonly TimeSpan SharedSnapshotAge = TimeSpan.FromSeconds(1);

    /// <summary>How many snapshots of the process table have been taken (the costly step): the scale test counts them.</summary>
    internal static long SnapshotsTaken => Interlocked.Read(ref s_snapshotsTaken);
    private static long s_snapshotsTaken;

    /// <summary>
    /// The process table, taken at most once per <see cref="SharedSnapshotAge"/> for the whole daemon. Every terminal
    /// used to take its own (one full walk of /proc per terminal every two seconds), so the cost of finding the agents
    /// grew with the number of terminals times the number of processes; now it is one walk a second however many
    /// terminals ask. A caller compares snapshots by reference to tell a new one from the one it already read.
    /// </summary>
    internal static IReadOnlyList<ProcInfo> SharedSnapshot() => SharedSnapshot(SharedSnapshotAge);

    /// <summary>The process table as it is now, for a question about what has just started; every later caller shares it.</summary>
    internal static IReadOnlyList<ProcInfo> FreshSnapshot() => SharedSnapshot(TimeSpan.Zero);

    private static IReadOnlyList<ProcInfo> SharedSnapshot(TimeSpan maxAge)
    {
        lock (s_sharedLock)
        {
            var now = SharedClock.GetUtcNow().UtcDateTime.Ticks / TimeSpan.TicksPerMillisecond;
            if (now - s_sharedAtMs >= 0 && now - s_sharedAtMs < maxAge.TotalMilliseconds) return s_shared;
            s_shared = SnapshotSource?.Invoke() ?? Snapshot();
            s_sharedIndex = null;
            s_sharedAtMs = now;
            return s_shared;
        }
    }

    /// <summary>Test seam: where the shared snapshot comes from (null: this machine's process table).</summary>
    internal static Func<IReadOnlyList<ProcInfo>>? SnapshotSource { get; set; }

    /// <summary>Test seam: the clock the shared snapshot's age is measured by.</summary>
    internal static TimeProvider SharedClock { get; set; } = TimeProvider.System;

    /// <summary>A snapshot of this machine's processes, or empty where it cannot be read (macOS).</summary>
    internal static IReadOnlyList<ProcInfo> Snapshot()
    {
        Interlocked.Increment(ref s_snapshotsTaken);
        try
        {
            if (OperatingSystem.IsWindows()) return WindowsSnapshot();
            if (OperatingSystem.IsLinux()) return LinuxSnapshot();
        }
        catch (Exception)
        {
            // A table that cannot be read is "no agent seen", never an error in the activity poll.
        }
        return [];
    }

    private static readonly ProcTableReader s_proc = new("/proc");

    private static List<ProcInfo> LinuxSnapshot() => s_proc.Walk();

    /// <summary>How long a command line is trusted before it is read again although its process looks unchanged.</summary>
    internal static readonly TimeSpan CmdlineMaxAge = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Walks a <c>/proc</c>-shaped tree, remembering the command lines of the processes the last walk saw. A command
    /// line is fixed at exec, and an exec changes the process's name (comm) with it, so a pid whose start time and comm
    /// are what they were is the same program and its cmdline is not read again. Every walk used to read both files of
    /// every process on the host (and through a stream and a string each): on an agent host with builds running, a
    /// thousand opens and a few hundred kilobytes of garbage a second for command lines that had not changed. An entry
    /// is still re-read after <see cref="CmdlineMaxAge"/>, for a program that rewrites its own argv without renaming
    /// itself.
    /// </summary>
    internal sealed class ProcTableReader(string root, Func<long>? clockMs = null)
    {
        private sealed class Cached(long start, byte[] comm, string name, string[] args, string? host, long readAtMs)
        {
            public readonly long Start = start;
            public readonly byte[] Comm = comm;
            public readonly string Name = name;
            public readonly string[] Args = args;
            public readonly string? Host = host;
            public readonly long ReadAtMs = readAtMs;
            public long SeenIn;
        }

        private readonly object _lock = new();
        private readonly Dictionary<int, Cached> _cmdlines = new();
        private readonly byte[] _stat = new byte[ProcFile.StatBytes];
        private readonly Func<long> _clockMs = clockMs ?? (() => Environment.TickCount64);
        private long _walk;

        /// <summary>How many cmdline files the walks have read (the regression guard counts them).</summary>
        public long CmdlinesRead { get; private set; }

        /// <summary>How many processes' command lines are remembered.</summary>
        public int Remembered { get { lock (_lock) return _cmdlines.Count; } }

        public List<ProcInfo> Walk()
        {
            var list = new List<ProcInfo>();
            lock (_lock)
            {
                var walk = ++_walk;
                var nowMs = _clockMs();
                foreach (var pid in ProcFile.Pids(root))
                {
                    try
                    {
                        var n = ProcFile.Read(root, pid, "stat"u8, _stat);
                        if (n <= 0) continue; // it exited while we looked
                        if (ParseStat(_stat.AsSpan(0, n)) is not { } st) continue;
                        var comm = _stat.AsSpan(st.CommStart, st.CommLength);
                        if (!_cmdlines.TryGetValue(pid, out var cached) || cached.Start != st.Start
                            || !comm.SequenceEqual(cached.Comm) || nowMs - cached.ReadAtMs >= CmdlineMaxAge.TotalMilliseconds)
                        {
                            var commText = System.Text.Encoding.UTF8.GetString(comm);
                            var args = Array.Empty<string>();
                            try
                            {
                                CmdlinesRead++;
                                args = File.ReadAllText(Path.Combine(root, pid.ToString(System.Globalization.CultureInfo.InvariantCulture), "cmdline")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                            }
                            catch (IOException) { }
                            // comm is cut to 15 chars; argv[0] is the full name when the process has one.
                            var name = args.Length > 0 ? args[0] : commText;
                            cached = new Cached(st.Start, comm.ToArray(), name, args.Length > 1 ? args[1..] : [],
                                AgentCatalog.Find(Normalise(name)) is { SharesName: true } ? HostOf(root, pid) : null, nowMs);
                            _cmdlines[pid] = cached;
                        }
                        cached.SeenIn = walk;
                        list.Add(new ProcInfo(pid, st.ParentPid, cached.Name, cached.Args, st.Cpu, cached.Host));
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                // A process that has gone takes its line with it, so the cache is never larger than the table.
                if (_cmdlines.Count > list.Count)
                    foreach (var (pid, c) in _cmdlines)
                        if (c.SeenIn != walk) _cmdlines.Remove(pid);
            }
            return list;
        }
    }

    internal readonly record struct StatFields(int CommStart, int CommLength, int ParentPid, long Cpu, long Start);

    /// <summary>
    /// <c>pid (comm) state ppid …</c> — comm may contain spaces and parentheses, so it is cut at the LAST ')'. The CPU
    /// is utime + stime + cutime + cstime (fields 14-17): its own and that of the children it has reaped, so a make
    /// whose compilers each live a second still shows the work they did; -1 when they cannot be read. Start is
    /// field 22. Null for a line that is not a stat line.
    /// </summary>
    internal static StatFields? ParseStat(ReadOnlySpan<byte> stat)
    {
        var open = stat.IndexOf((byte)'(');
        var close = stat.LastIndexOf((byte)')');
        if (open < 0 || close < open || close + 2 > stat.Length) return null;
        var rest = stat[(close + 2)..];
        // rest[0] is field 3 (state); field f is rest[f - 3].
        int ppid = 0;
        long cpu = 0, start = -1;
        var cpuOk = true;
        var field = 3;
        while (rest.Length > 0 && field <= 22)
        {
            var space = rest.IndexOf((byte)' ');
            var token = space < 0 ? rest : rest[..space];
            if (token.EndsWith((ReadOnlySpan<byte>)[(byte)'\n'])) token = token[..^1];
            switch (field)
            {
                case 4:
                    if (!System.Buffers.Text.Utf8Parser.TryParse(token, out ppid, out var c4) || c4 != token.Length) return null;
                    break;
                case >= 14 and <= 17:
                    if (System.Buffers.Text.Utf8Parser.TryParse(token, out long v, out var cv) && cv == token.Length) cpu += v;
                    else cpuOk = false;
                    break;
                case 22:
                    if (System.Buffers.Text.Utf8Parser.TryParse(token, out long st, out var cs) && cs == token.Length) start = st;
                    break;
            }
            field++;
            if (space < 0) break;
            rest = rest[(space + 1)..];
        }
        if (field <= 4) return null;
        return new StatFields(open + 1, close - open - 1, ppid, cpuOk && field > 17 ? cpu : -1, start);
    }

    // Windows: Toolhelp gives pid, parent and exe name cheaply. It has no command line, so an
    // interpreter-hosted agent is found by its own exe (claude.exe, codex.exe) and not by script.
    internal static List<ProcInfo> WindowsProcesses() => OperatingSystem.IsWindows() ? WindowsSnapshot() : [];

    private static List<ProcInfo> WindowsSnapshot()
    {
        var list = new List<ProcInfo>();
        var snap = CreateToolhelp32Snapshot(0x2 /* TH32CS_SNAPPROCESS */, 0);
        if (snap == (IntPtr)(-1)) return list;
        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32First(snap, ref entry)) return list;
            do
            {
                list.Add(new ProcInfo((int)entry.ProcessId, (int)entry.ParentProcessId, entry.ExeFile, []));
            } while (Process32Next(snap, ref entry));
        }
        finally { CloseHandle(snap); }
        return list;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public UIntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
