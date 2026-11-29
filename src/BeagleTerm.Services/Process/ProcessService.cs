using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SysProcess = System.Diagnostics.Process;

namespace BeagleTerm.PowerShell.Process;

/// <summary>
/// Provides process listing, tree building, and stop operations.
/// All async methods accept CancellationToken and return error-safe results.
/// </summary>
public sealed class ProcessService
{
    private static readonly long TotalMemoryBytes = GetTotalMemoryBytes();

    /// <summary>
    /// Lists processes with optional filtering, sorting, and detail inclusion.
    /// </summary>
    public async Task<ProcessEntry[]> GetProcessesAsync(
        string? name = null,
        int? id = null,
        string? user = null,
        bool tree = false,
        bool threads = false,
        bool connections = false,
        ProcessSortField sort = ProcessSortField.Name,
        bool descending = false,
        int? top = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var processes = SysProcess.GetProcesses();
            try
            {
                var entries = new List<ProcessEntry>();

                foreach (var proc in processes)
                {
                    ct.ThrowIfCancellationRequested();

                    using (proc)
                    {
                        if (id.HasValue && proc.Id != id.Value)
                            continue;

                        if (name is not null && !proc.ProcessName.Contains(name, StringComparison.OrdinalIgnoreCase))
                            continue;

                        var entry = BuildProcessEntry(proc, threads, connections);

                        if (user is not null && !string.Equals(entry.User, user, StringComparison.OrdinalIgnoreCase))
                            continue;

                        entries.Add(entry);
                    }
                }

                if (tree)
                    entries = BuildTree(entries);

                var sorted = SortEntries(entries, sort, descending);

                if (top.HasValue && top.Value > 0)
                    sorted = sorted.Take(top.Value);

                return sorted.ToArray();
            }
            finally
            {
                // Dispose any processes not yet disposed (safety net for early exit)
                foreach (var proc in processes)
                {
                    try { proc.Dispose(); }
                    catch { /* already disposed */ }
                }
            }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops a process by PID, optionally killing its child tree.
    /// When graceful is true, sends SIGTERM first and waits up to timeoutSeconds before SIGKILL.
    /// Returns true if the process was stopped.
    /// </summary>
    public async Task<bool> StopProcessAsync(
        int pid,
        bool graceful = true,
        int timeoutSeconds = 5,
        bool tree = false,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            SysProcess proc;
            try
            {
                proc = SysProcess.GetProcessById(pid);
            }
            catch (ArgumentException)
            {
                return false; // Process does not exist
            }

            using (proc)
            {
                if (tree)
                    StopChildProcesses(pid, graceful, timeoutSeconds, ct);

                // The root's force kill takes its whole tree when one was asked for: where the
                // children cannot be walked (no /proc), that is the only part of the tree reached.
                return StopSingleProcess(proc, graceful, timeoutSeconds, killTree: tree);
            }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds a process tree rooted at the given PID (or all processes if null),
    /// limited to the specified depth.
    /// </summary>
    public async Task<ProcessEntry[]> GetProcessTreeAsync(
        int? rootPid = null,
        int? depth = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var processes = SysProcess.GetProcesses();
            try
            {
                var entries = new List<ProcessEntry>();
                foreach (var proc in processes)
                {
                    ct.ThrowIfCancellationRequested();
                    using (proc)
                    {
                        entries.Add(BuildProcessEntry(proc, includeThreads: false, includeConnections: false));
                    }
                }

                var tree = BuildTree(entries, rootPid);

                if (depth.HasValue)
                    tree = TrimTreeDepth(tree, depth.Value);

                return tree.ToArray();
            }
            finally
            {
                foreach (var proc in processes)
                {
                    try { proc.Dispose(); }
                    catch { /* already disposed */ }
                }
            }
        }, ct).ConfigureAwait(false);
    }


    private static ProcessEntry BuildProcessEntry(SysProcess proc, bool includeThreads, bool includeConnections)
    {
        var pid = proc.Id;
        var processName = proc.ProcessName;

        DateTime? startTime = null;
        TimeSpan? uptime = null;
        int? priority = null;
        int? sessionId = null;
        string? executablePath = null;
        TimeSpan cpuTime = TimeSpan.Zero;
        TimeSpan cpuUserTime = TimeSpan.Zero;
        TimeSpan cpuKernelTime = TimeSpan.Zero;
        long memoryResident = 0;
        long memoryVirtual = 0;
        long memoryPrivate = 0;
        int handleCount = 0;
        int threadCount = 0;

        try { startTime = proc.StartTime.ToUniversalTime(); }
        catch { /* access denied for system processes */ }

        if (startTime.HasValue)
            uptime = DateTime.UtcNow - startTime.Value;

        try { priority = proc.BasePriority; }
        catch { /* access denied */ }

        try { sessionId = proc.SessionId; }
        catch { /* access denied */ }

        try { executablePath = proc.MainModule?.FileName; }
        catch { /* access denied or 32/64-bit mismatch */ }

        try { cpuTime = proc.TotalProcessorTime; }
        catch { /* access denied */ }

        try { cpuUserTime = proc.UserProcessorTime; }
        catch { /* access denied */ }

        try { cpuKernelTime = proc.PrivilegedProcessorTime; }
        catch { /* access denied */ }

        try { memoryResident = proc.WorkingSet64; }
        catch { /* access denied */ }

        try { memoryVirtual = proc.VirtualMemorySize64; }
        catch { /* access denied */ }

        try { memoryPrivate = proc.PrivateMemorySize64; }
        catch { /* access denied */ }

        try { handleCount = proc.HandleCount; }
        catch { /* access denied */ }

        try { threadCount = proc.Threads.Count; }
        catch { /* access denied */ }

        var memoryPercent = TotalMemoryBytes > 0
            ? (double)memoryResident / TotalMemoryBytes * 100
            : 0;

        var status = GetProcessStatus(pid);
        var commandLine = ReadCommandLine(pid);
        var user = ReadProcessUser(pid);
        var parentId = ReadParentPid(pid);

        List<ProcessThreadInfo>? threadInfos = null;
        if (includeThreads)
            threadInfos = GetThreadInfos(proc);

        List<ProcessConnection>? connectionInfos = null;
        if (includeConnections)
            connectionInfos = GetNetworkConnectionsForPid(pid);

        return new ProcessEntry
        {
            Id = pid,
            Name = processName,
            CommandLine = commandLine,
            ExecutablePath = executablePath,
            User = user,
            Status = status,
            StartTime = startTime,
            Uptime = uptime,
            Priority = priority,
            ParentId = parentId,
            SessionId = sessionId,
            Resource = new ProcessResource
            {
                CpuTime = cpuTime,
                CpuUserTime = cpuUserTime,
                CpuKernelTime = cpuKernelTime,
                MemoryResident = memoryResident,
                MemoryVirtual = memoryVirtual,
                MemoryPrivate = memoryPrivate,
                MemoryPercent = Math.Round(memoryPercent, 2),
                HandleCount = handleCount,
                ThreadCount = threadCount,
            },
            Threads = threadInfos,
            Connections = connectionInfos,
        };
    }

    private static ProcessStatus GetProcessStatus(int pid)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return ProcessStatus.Running;

        try
        {
            var statusPath = $"/proc/{pid}/status";
            foreach (var line in File.ReadLines(statusPath))
            {
                if (!line.StartsWith("State:", StringComparison.Ordinal))
                    continue;

                var stateChar = line.AsSpan(6).TrimStart();
                if (stateChar.Length == 0)
                    return ProcessStatus.Unknown;

                return stateChar[0] switch
                {
                    'R' => ProcessStatus.Running,
                    'S' => ProcessStatus.Sleeping,
                    'D' => ProcessStatus.Sleeping, // uninterruptible sleep
                    'T' or 't' => ProcessStatus.Stopped,
                    'Z' => ProcessStatus.Zombie,
                    'I' => ProcessStatus.Idle,
                    _ => ProcessStatus.Unknown,
                };
            }
        }
        catch
        {
            // /proc not accessible or process gone
        }

        return ProcessStatus.Unknown;
    }

    private static string? ReadCommandLine(int pid)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return null;

        try
        {
            var cmdlinePath = $"/proc/{pid}/cmdline";
            var bytes = File.ReadAllBytes(cmdlinePath);
            if (bytes.Length == 0)
                return null;

            // cmdline is null-separated; replace nulls with spaces
            for (var i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] == 0)
                    bytes[i] = (byte)' ';
            }

            return Encoding.UTF8.GetString(bytes).TrimEnd();
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadProcessUser(int pid)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return null;

        try
        {
            var statusPath = $"/proc/{pid}/status";
            foreach (var line in File.ReadLines(statusPath))
            {
                if (!line.StartsWith("Uid:", StringComparison.Ordinal))
                    continue;

                // Format: "Uid:\treal\teffective\tsaved\tfs"
                var parts = line.AsSpan(4).Trim().ToString().Split('\t', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0 && int.TryParse(parts[0], out var uid))
                    return ResolveUsername(uid);

                break;
            }
        }
        catch
        {
            // /proc not accessible
        }

        return null;
    }

    private static string ResolveUsername(int uid)
    {
        try
        {
            foreach (var line in File.ReadLines("/etc/passwd"))
            {
                var parts = line.Split(':');
                if (parts.Length >= 3 && int.TryParse(parts[2], out var entryUid) && entryUid == uid)
                    return parts[0];
            }
        }
        catch
        {
            // /etc/passwd not readable
        }

        return uid.ToString(CultureInfo.InvariantCulture);
    }

    private static List<ProcessThreadInfo> GetThreadInfos(SysProcess proc)
    {
        var infos = new List<ProcessThreadInfo>();

        try
        {
            foreach (System.Diagnostics.ProcessThread thread in proc.Threads)
            {
                string state;
                TimeSpan cpuTime;
                int priority;
                string? waitReason = null;

                try { state = thread.ThreadState.ToString(); }
                catch { state = "Unknown"; }

                try { cpuTime = thread.TotalProcessorTime; }
                catch { cpuTime = TimeSpan.Zero; }

                try { priority = thread.BasePriority; }
                catch { priority = 0; }

                try
                {
                    if (thread.ThreadState == System.Diagnostics.ThreadState.Wait)
                        waitReason = thread.WaitReason.ToString();
                }
                catch { /* not in wait state or access denied */ }

                infos.Add(new ProcessThreadInfo
                {
                    Id = thread.Id,
                    State = state,
                    CpuTime = cpuTime,
                    Priority = priority,
                    WaitReason = waitReason,
                });
            }
        }
        catch
        {
            // Process exited or access denied
        }

        return infos;
    }

    private static List<ProcessConnection>? GetNetworkConnectionsForPid(int pid)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return null;

        var connections = new List<ProcessConnection>();

        // Resolve the set of inodes owned by this PID from /proc/{pid}/fd
        HashSet<long> pidInodes;
        try
        {
            pidInodes = GetSocketInodesForPid(pid);
        }
        catch
        {
            return null;
        }

        if (pidInodes.Count == 0)
            return connections;

        ParseProcNetFile("/proc/net/tcp", "tcp", pidInodes, connections);
        ParseProcNetFile("/proc/net/tcp6", "tcp6", pidInodes, connections);
        ParseProcNetFile("/proc/net/udp", "udp", pidInodes, connections);
        ParseProcNetFile("/proc/net/udp6", "udp6", pidInodes, connections);

        return connections;
    }

    private static HashSet<long> GetSocketInodesForPid(int pid)
    {
        var inodes = new HashSet<long>();
        var fdDir = $"/proc/{pid}/fd";

        if (!Directory.Exists(fdDir))
            return inodes;

        foreach (var fdPath in Directory.EnumerateFiles(fdDir))
        {
            try
            {
                var link = File.ResolveLinkTarget(fdPath, returnFinalTarget: false);
                var target = link?.FullName;
                if (target is null)
                    continue;

                // socket:[12345]
                if (target.StartsWith("socket:[", StringComparison.Ordinal) && target.EndsWith(']'))
                {
                    var inodeStr = target.AsSpan(8, target.Length - 9);
                    if (long.TryParse(inodeStr, out var inode))
                        inodes.Add(inode);
                }
            }
            catch
            {
                // fd disappeared or access denied
            }
        }

        return inodes;
    }

    private static void ParseProcNetFile(string path, string protocol, HashSet<long> pidInodes, List<ProcessConnection> results)
    {
        try
        {
            var firstLine = true;
            foreach (var line in File.ReadLines(path))
            {
                if (firstLine)
                {
                    firstLine = false;
                    continue; // skip header
                }

                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 10)
                    continue;

                // Column 9 (0-indexed) is the inode
                if (!long.TryParse(parts[9], out var inode) || !pidInodes.Contains(inode))
                    continue;

                var (localAddr, localPort) = ParseHexEndpoint(parts[1], protocol.Contains('6'));
                var (remoteAddr, remotePort) = ParseHexEndpoint(parts[2], protocol.Contains('6'));
                var state = ParseTcpState(parts[3]);

                results.Add(new ProcessConnection
                {
                    Protocol = protocol,
                    LocalAddress = localAddr,
                    LocalPort = localPort,
                    RemoteAddress = remoteAddr == "0.0.0.0" || remoteAddr == "::" ? null : remoteAddr,
                    RemotePort = remotePort == 0 ? null : remotePort,
                    State = state,
                });
            }
        }
        catch
        {
            // File not accessible
        }
    }

    private static (string Address, int Port) ParseHexEndpoint(string hexEndpoint, bool isIpv6)
    {
        // Format: ADDR:PORT (hex)
        var colonIdx = hexEndpoint.IndexOf(':');
        if (colonIdx < 0)
            return ("?", 0);

        var addrHex = hexEndpoint[..colonIdx];
        var portHex = hexEndpoint[(colonIdx + 1)..];

        var port = int.Parse(portHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

        if (isIpv6)
        {
            // IPv6: 32 hex chars representing 16 bytes in host byte order (per 4-byte group)
            if (addrHex.Length != 32)
                return ("?", port);

            var sb = new StringBuilder(39);
            for (var i = 0; i < 32; i += 8)
            {
                // Each 4-byte group is in little-endian order
                var group = addrHex.Substring(i, 8);
                var reversed = ReverseHexBytes(group);
                if (sb.Length > 0) sb.Append(':');
                // Split into two 16-bit halves for proper IPv6 notation
                sb.Append(reversed[..4]);
                sb.Append(':');
                sb.Append(reversed[4..]);
            }

            return (sb.ToString(), port);
        }
        else
        {
            // IPv4: 8 hex chars in little-endian byte order
            if (addrHex.Length != 8)
                return ("?", port);

            var addrInt = uint.Parse(addrHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var b0 = addrInt & 0xFF;
            var b1 = (addrInt >> 8) & 0xFF;
            var b2 = (addrInt >> 16) & 0xFF;
            var b3 = (addrInt >> 24) & 0xFF;

            return ($"{b0}.{b1}.{b2}.{b3}", port);
        }
    }

    private static string ReverseHexBytes(string hex)
    {
        // Reverse byte order in a hex string: "0100007F" -> "7F000001"
        var chars = new char[hex.Length];
        for (var i = 0; i < hex.Length; i += 2)
        {
            chars[i] = hex[hex.Length - 2 - i];
            chars[i + 1] = hex[hex.Length - 1 - i];
        }
        return new string(chars);
    }

    private static string ParseTcpState(string hexState)
    {
        return hexState switch
        {
            "01" => "ESTABLISHED",
            "02" => "SYN_SENT",
            "03" => "SYN_RECV",
            "04" => "FIN_WAIT1",
            "05" => "FIN_WAIT2",
            "06" => "TIME_WAIT",
            "07" => "CLOSE",
            "08" => "CLOSE_WAIT",
            "09" => "LAST_ACK",
            "0A" => "LISTEN",
            "0B" => "CLOSING",
            _ => "UNKNOWN",
        };
    }

    private static List<ProcessEntry> BuildTree(List<ProcessEntry> entries, int? rootPid = null)
    {
        var byId = new Dictionary<int, ProcessEntry>(entries.Count);
        var childrenMap = new Dictionary<int, List<ProcessEntry>>();

        foreach (var entry in entries)
        {
            byId[entry.Id] = entry;
        }

        // Group entries by parent — only for entries with a known parent PID.
        // Entries with null ParentId are treated as roots (avoids the ?? 0 trap
        // where all null-parent processes appear as children of PID 0 on Windows).
        foreach (var entry in entries)
        {
            if (!entry.ParentId.HasValue) continue;
            var parentId = entry.ParentId.Value;
            if (!childrenMap.TryGetValue(parentId, out var list))
            {
                list = [];
                childrenMap[parentId] = list;
            }
            list.Add(entry);
        }

        // Recursively attach children with a cycle guard (inProgress tracks the
        // ancestor chain so PID-reuse cycles don't cause a stack overflow).
        ProcessEntry AttachChildren(ProcessEntry entry, int depth, HashSet<int> inProgress)
        {
            List<ProcessEntry>? children = null;
            if (childrenMap.TryGetValue(entry.Id, out var childList))
            {
                var safeChildren = new List<ProcessEntry>(childList.Count);
                foreach (var child in childList)
                {
                    if (!inProgress.Add(child.Id)) continue; // cycle — skip
                    safeChildren.Add(AttachChildren(child, depth + 1, inProgress));
                    inProgress.Remove(child.Id);
                }
                if (safeChildren.Count > 0)
                    children = safeChildren;
            }

            return entry with { Children = children, TreeDepth = depth };
        }

        if (rootPid.HasValue)
        {
            if (byId.TryGetValue(rootPid.Value, out var root))
                return [AttachChildren(root, 0, [root.Id])];

            return [];
        }

        // Return roots: entries whose parent is not in the set
        var roots = entries
            .Where(e => !e.ParentId.HasValue || !byId.ContainsKey(e.ParentId.Value))
            .Select(e => AttachChildren(e, 0, [e.Id]))
            .ToList();

        return roots;
    }

    private static List<ProcessEntry> TrimTreeDepth(List<ProcessEntry> entries, int maxDepth)
    {
        ProcessEntry Trim(ProcessEntry entry, int currentDepth)
        {
            if (currentDepth >= maxDepth)
                return entry with { Children = null };

            var trimmedChildren = entry.Children?
                .Select(c => Trim(c, currentDepth + 1))
                .ToList();

            return entry with { Children = trimmedChildren };
        }

        return entries.Select(e => Trim(e, 0)).ToList();
    }

    private static IEnumerable<ProcessEntry> SortEntries(List<ProcessEntry> entries, ProcessSortField sort, bool descending)
    {
        IOrderedEnumerable<ProcessEntry> ordered = sort switch
        {
            ProcessSortField.Name => entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
            ProcessSortField.Cpu => entries.OrderBy(e => e.Resource.CpuTime),
            ProcessSortField.Memory => entries.OrderBy(e => e.Resource.MemoryResident),
            ProcessSortField.Threads => entries.OrderBy(e => e.Resource.ThreadCount),
            ProcessSortField.Handles => entries.OrderBy(e => e.Resource.HandleCount),
            ProcessSortField.StartTime => entries.OrderBy(e => e.StartTime ?? DateTime.MinValue),
            ProcessSortField.Id => entries.OrderBy(e => e.Id),
            _ => entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
        };

        return descending ? ordered.Reverse() : ordered;
    }

    private static bool StopSingleProcess(SysProcess proc, bool graceful, int timeoutSeconds, bool killTree = false)
    {
        try
        {
            if (proc.HasExited)
                return true;

            if (graceful)
            {
                // The graceful request is the platform's own: a window close on Windows, SIGTERM
                // on Unix. CloseMainWindow alone was used everywhere, and on Unix (no main window)
                // it does nothing, so every "graceful" stop waited out its timeout and SIGKILLed.
                RequestExit(proc);
                if (proc.WaitForExit(timeoutSeconds * 1000))
                    return true;
            }

            proc.Kill(entireProcessTree: killTree);
            return proc.WaitForExit(3000);
        }
        catch (InvalidOperationException)
        {
            return true; // Process already exited
        }
        catch
        {
            return false;
        }
    }

    private static void RequestExit(SysProcess proc)
    {
        if (OperatingSystem.IsWindows())
            proc.CloseMainWindow();
        else
            BeagleTerm.Utilities.UnixSignal.Send(proc.Id, BeagleTerm.Utilities.UnixSignal.SIGTERM);
    }

    private static void StopChildProcesses(int parentPid, bool graceful, int timeoutSeconds, CancellationToken ct)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            // No /proc to walk: the root's own force kill takes the tree (killTree), and a
            // graceful stop reaches the root alone.
            return;
        }

        // On Linux, find children via /proc
        var childPids = new List<int>();
        try
        {
            foreach (var proc in SysProcess.GetProcesses())
            {
                ct.ThrowIfCancellationRequested();
                using (proc)
                {
                    var ppid = ReadParentPid(proc.Id);
                    if (ppid == parentPid)
                        childPids.Add(proc.Id);
                }
            }
        }
        catch
        {
            // Enumeration failed
        }

        // Kill children bottom-up (recurse first)
        foreach (var childPid in childPids)
        {
            ct.ThrowIfCancellationRequested();
            StopChildProcesses(childPid, graceful, timeoutSeconds, ct);

            try
            {
                using var childProc = SysProcess.GetProcessById(childPid);
                StopSingleProcess(childProc, graceful, timeoutSeconds);
            }
            catch
            {
                // Child already gone
            }
        }
    }

    private static int? ReadParentPid(int pid)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return null;

        try
        {
            var statusPath = $"/proc/{pid}/status";
            foreach (var line in File.ReadLines(statusPath))
            {
                if (!line.StartsWith("PPid:", StringComparison.Ordinal))
                    continue;

                var ppidStr = line.AsSpan(5).Trim();
                if (int.TryParse(ppidStr, out var ppid))
                    return ppid;

                break;
            }
        }
        catch
        {
            // /proc not accessible
        }

        return null;
    }

    private static long GetTotalMemoryBytes()
    {
        try
        {
            var info = GC.GetGCMemoryInfo();
            return info.TotalAvailableMemoryBytes;
        }
        catch
        {
            return 0;
        }
    }
}
