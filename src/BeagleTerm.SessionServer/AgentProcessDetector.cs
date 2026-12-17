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
    internal sealed record ProcInfo(int Pid, int ParentPid, string Name, IReadOnlyList<string> Args, long CpuTicks = -1);

    private static readonly HashSet<string> Interpreters = new(StringComparer.OrdinalIgnoreCase)
        { "node", "bun", "deno", "python", "python3", "npx", "dotnet" };

    /// <summary>The agent running under <paramref name="rootPid"/> (the root itself included), or null.</summary>
    internal static string? Find(int rootPid, IReadOnlyList<ProcInfo> processes)
    {
        if (rootPid <= 0) return null;
        var byParent = processes.ToLookup(p => p.ParentPid);
        var byPid = new Dictionary<int, ProcInfo>();
        foreach (var p in processes) byPid[p.Pid] = p;

        // Breadth first, so the agent nearest the shell wins over something it spawned. Bounded: a
        // process table is a tree, but a pid reuse race can make it cyclic in a snapshot.
        var seen = new HashSet<int> { rootPid };
        var queue = new Queue<int>();
        queue.Enqueue(rootPid);
        while (queue.Count > 0 && seen.Count < 4096)
        {
            var pid = queue.Dequeue();
            if (byPid.TryGetValue(pid, out var info) && Match(info) is { } agent) return agent;
            foreach (var child in byParent[pid])
                if (seen.Add(child.Pid)) queue.Enqueue(child.Pid);
        }
        return null;
    }

    internal static string? Match(ProcInfo p)
    {
        var name = Normalise(p.Name);
        if (ActivityClassifier.IsAgentProgram(name)) return name;
        if (Interpreters.Contains(name))
        {
            foreach (var arg in p.Args.Take(4))
            {
                if (arg.StartsWith('-')) continue;
                var script = Normalise(arg);
                if (ActivityClassifier.IsAgentProgram(script)) return script;
            }
        }
        return null;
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
        var byParent = processes.ToLookup(p => p.ParentPid);
        if (!processes.Any(p => p.Pid == rootPid)) return null;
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
    internal static IReadOnlyList<ProcInfo> SharedSnapshot()
    {
        lock (s_sharedLock)
        {
            var now = SharedClock.GetUtcNow().UtcDateTime.Ticks / TimeSpan.TicksPerMillisecond;
            if (now - s_sharedAtMs >= 0 && now - s_sharedAtMs < SharedSnapshotAge.TotalMilliseconds) return s_shared;
            s_shared = SnapshotSource?.Invoke() ?? Snapshot();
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

    private static List<ProcInfo> LinuxSnapshot()
    {
        var list = new List<ProcInfo>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
            try
            {
                var stat = File.ReadAllText(Path.Combine(dir, "stat"));
                // pid (comm) state ppid …  — comm may contain spaces and parentheses, so cut at the LAST ')'.
                var close = stat.LastIndexOf(')');
                var open = stat.IndexOf('(');
                if (close < 0 || open < 0) continue;
                var comm = stat[(open + 1)..close];
                var rest = stat[(close + 2)..].Split(' ');
                if (rest.Length < 2 || !int.TryParse(rest[1], out var ppid)) continue;
                // utime, stime, cutime and cstime, fields 14-17 of stat (rest[0] is field 3): its own CPU and that of the
                // children it has reaped, so a make whose compilers each live a second still shows the work they did.
                long cpu = -1;
                if (rest.Length > 14)
                {
                    long sum = 0;
                    for (var f = 11; f <= 14 && cpu == -1; f++)
                        if (long.TryParse(rest[f], out var v)) sum += v; else cpu = -2;
                    cpu = cpu == -2 ? -1 : sum;
                }
                var args = Array.Empty<string>();
                try
                {
                    args = File.ReadAllText(Path.Combine(dir, "cmdline")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                }
                catch (IOException) { }
                // comm is cut to 15 chars; argv[0] is the full name when the process has one.
                var name = args.Length > 0 ? args[0] : comm;
                list.Add(new ProcInfo(pid, ppid, name, args.Skip(1).ToArray(), cpu));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return list;
    }

    // Windows: Toolhelp gives pid, parent and exe name cheaply. It has no command line, so an
    // interpreter-hosted agent is found by its own exe (claude.exe, codex.exe) and not by script.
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
