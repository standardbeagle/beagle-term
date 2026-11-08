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
    internal sealed record ProcInfo(int Pid, int ParentPid, string Name, IReadOnlyList<string> Args);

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

    // ---- the live process table -----------------------------------------------------------

    /// <summary>A snapshot of this machine's processes, or empty where it cannot be read (macOS).</summary>
    internal static IReadOnlyList<ProcInfo> Snapshot()
    {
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
                var args = Array.Empty<string>();
                try
                {
                    args = File.ReadAllText(Path.Combine(dir, "cmdline")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                }
                catch (IOException) { }
                // comm is cut to 15 chars; argv[0] is the full name when the process has one.
                var name = args.Length > 0 ? args[0] : comm;
                list.Add(new ProcInfo(pid, ppid, name, args.Skip(1).ToArray()));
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
