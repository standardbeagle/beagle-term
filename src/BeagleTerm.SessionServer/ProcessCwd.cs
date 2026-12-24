using System.Runtime.InteropServices;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What the host's operating system says about where a running process is. One reader per platform, chosen once
/// (<see cref="ProcessCwd.Platform"/>): Linux reads <c>/proc/&lt;pid&gt;/cwd</c>, Windows the current directory in
/// the process's PEB, macOS <c>proc_pidinfo(PROC_PIDVNODEPATHINFO)</c>. Every read is bounded and answers null
/// rather than throwing: a process that is gone, belongs to someone else or cannot be read is "unknown".
/// </summary>
internal interface IProcessCwdReader
{
    /// <summary>The process's current directory, or null.</summary>
    string? CwdOf(int pid);

    /// <summary>
    /// The program a terminal's root process is running in front of the user, where the platform has no foreground
    /// process group to ask (Windows: the newest direct child of the shell). Null where it has nothing to add (Linux
    /// asks the tty, <see cref="PtyScreenOwners"/>) or where there is none.
    /// </summary>
    int? ForegroundChildOf(int rootPid);

    /// <summary>The process's whole command line, program first, or null where it cannot be read. It can hold a secret: never logged.</summary>
    IReadOnlyList<string>? ArgvOf(int pid) => null;
}

/// <summary>
/// Where a terminal is NOW, from the facts the daemon has, in the order they are trusted:
/// <list type="number">
/// <item>what its shell last reported (<c>OSC 7</c> / <c>OSC 9;9</c>), when that is a directory of this computer —
/// the only fact that follows PowerShell's <c>Set-Location</c>, which never changes the process's own directory;</item>
/// <item>the directory of the program in its foreground (the tty's process group on Linux, the newest child of the
/// shell on Windows);</item>
/// <item>the directory of its own process.</item>
/// </list>
/// The caller (<see cref="ProcessRpcHandler.CurrentCwdOf"/>) falls back to where it was started, and rate-limits the
/// read. No other code asks the OS where a process is: a platform difference belongs in a reader, never in a branch.
/// </summary>
internal static class ProcessCwd
{
    /// <summary>This host's reader.</summary>
    internal static IProcessCwdReader Platform { get; } =
        OperatingSystem.IsLinux() ? new LinuxProcessCwd()
        : OperatingSystem.IsWindows() ? new WindowsProcessCwd()
        : OperatingSystem.IsMacOS() ? new MacProcessCwd()
        : new NoProcessCwd();

    /// <summary>
    /// A terminal's directory: <paramref name="reported"/> when it is a directory of this computer, else the
    /// foreground program's (<paramref name="foregroundPid"/>, else the reader's guess under <paramref name="pid"/>),
    /// else <paramref name="pid"/>'s own. Null when nothing is known.
    /// </summary>
    internal static string? Resolve(IProcessCwdReader reader, OscSignals.CwdReport? reported, int? pid, int? foregroundPid,
        Func<string, bool>? directoryExists = null)
    {
        if (AcceptReport(reported, directoryExists ?? Directory.Exists) is { } said) return said;
        if (pid is not > 0) return null;
        var front = foregroundPid is > 0 ? foregroundPid : Safe(() => reader.ForegroundChildOf(pid.Value));
        return (front is > 0 && front != pid ? Safe(() => reader.CwdOf(front.Value)) : null) ?? Safe(() => reader.CwdOf(pid.Value));
    }

    /// <summary>
    /// The reported directory, when it names a directory that exists here: an OSC 7 from another host (a shell over
    /// <c>ssh</c> inside the terminal) names its own host, and a path of another computer is not where this one is.
    /// </summary>
    internal static string? AcceptReport(OscSignals.CwdReport? report, Func<string, bool> directoryExists)
    {
        if (report is null || !Path.IsPathFullyQualified(report.Path)) return null;
        if (report.Host is { Length: > 0 } host && !IsThisHost(host)) return null;
        try
        {
            if (!directoryExists(report.Path)) return null;
            var full = Path.GetFullPath(report.Path);
            // A root ("/", "C:\") keeps its separator; anything else drops a trailing one.
            return Path.GetPathRoot(full) == full ? full : Path.TrimEndingDirectorySeparator(full);
        }
        catch (Exception) { return null; }
    }

    internal static bool IsThisHost(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            var machine = Environment.MachineName;
            if (host.Equals(machine, StringComparison.OrdinalIgnoreCase)) return true;
            // A fully qualified name for this computer (box.lan) is this computer.
            return host.StartsWith(machine + ".", StringComparison.OrdinalIgnoreCase)
                || host.Equals(BeagleTerm.Utilities.ComputerName.Current, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    private static T? Safe<T>(Func<T?> read)
    {
        try { return read(); }
        catch (Exception) { return default; }
    }
}

/// <summary>No way to ask: every terminal is where it started.</summary>
internal sealed class NoProcessCwd : IProcessCwdReader
{
    public string? CwdOf(int pid) => null;
    public int? ForegroundChildOf(int rootPid) => null;
}

/// <summary>Linux: <c>/proc/&lt;pid&gt;/cwd</c>. The foreground comes from the tty (<see cref="PtyScreenOwners"/>).</summary>
internal sealed class LinuxProcessCwd : IProcessCwdReader
{
    public string? CwdOf(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            var target = new DirectoryInfo($"/proc/{pid.ToString(System.Globalization.CultureInfo.InvariantCulture)}/cwd")
                .ResolveLinkTarget(returnFinalTarget: false)?.FullName;
            // A directory removed under the process reads "<path> (deleted)": no project lives there.
            return target is { Length: > 0 } && !target.EndsWith(" (deleted)", StringComparison.Ordinal) ? target : null;
        }
        catch (Exception) { return null; }
    }

    public int? ForegroundChildOf(int rootPid) => null;

    public IReadOnlyList<string>? ArgvOf(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            // An empty argument is an argument; only the end's terminators (and the padding of a renamed process) are not.
            var text = File.ReadAllText($"/proc/{pid.ToString(System.Globalization.CultureInfo.InvariantCulture)}/cmdline").TrimEnd('\0');
            return text.Length > 0 ? text.Split('\0') : null;
        }
        catch (Exception) { return null; }
    }
}

/// <summary>
/// macOS: <c>proc_pidinfo(pid, PROC_PIDVNODEPATHINFO)</c>, whose first member is the current directory's
/// <c>vnode_info_path</c> (a 152-byte <c>vnode_info</c>, then the path).
/// </summary>
internal sealed class MacProcessCwd : IProcessCwdReader
{
    private const int ProcPidVnodePathInfo = 9;
    private const int VnodeInfoBytes = 152;
    private const int MaxPathLen = 1024;
    private const int InfoBytes = 2 * (VnodeInfoBytes + MaxPathLen);

    [DllImport("libproc", EntryPoint = "proc_pidinfo")]
    private static extern int ProcPidInfo(int pid, int flavor, ulong arg, nint buffer, int size);

    public string? CwdOf(int pid)
    {
        if (pid <= 0 || !OperatingSystem.IsMacOS()) return null;
        var buffer = Marshal.AllocHGlobal(InfoBytes);
        try
        {
            if (ProcPidInfo(pid, ProcPidVnodePathInfo, 0, buffer, InfoBytes) != InfoBytes) return null;
            var path = Marshal.PtrToStringUTF8(buffer + VnodeInfoBytes);
            return path is { Length: > 0 } && path.Length < MaxPathLen ? path : null;
        }
        catch (Exception) { return null; }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    // TODO: a foreground program from the tty's process group (tcgetpgrp on the master), as Linux has.
    public int? ForegroundChildOf(int rootPid) => null;
}

/// <summary>
/// Windows: the <c>CurrentDirectory</c> of the process's <c>RTL_USER_PROCESS_PARAMETERS</c>, read through
/// <c>NtQueryInformationProcess</c> and <c>ReadProcessMemory</c>. 64-bit layouts only (the daemon is 64-bit); a
/// 32-bit (WOW64) process answers null, as does one still starting (<see cref="ReadCurrentDirectory"/>). A ConPTY has no foreground process group, so the foreground is the newest
/// live direct child of the shell (a native program PowerShell starts gets its current location as its directory).
/// </summary>
internal sealed class WindowsProcessCwd : IProcessCwdReader
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessVmRead = 0x0010;
    private const int PebProcessParametersOffset = 0x20;
    private const int ParametersCurrentDirectoryOffset = 0x38;
    private const int MaxPathBytes = 32767 * 2;
    /// <summary>A shell holds a handful of children; a fork bomb must not make a push slow.</summary>
    private const int MaxSnapshotEntries = 8192;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public nint ExitStatus;
        public nint PebBaseAddress;
        public nint AffinityMask;
        public nint BasePriority;
        public nint UniqueProcessId;
        public nint InheritedFromUniqueProcessId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(nint process, nint address, [Out] byte[] buffer, nint size, out nint read);

    [DllImport("kernel32.dll")]
    private static extern bool IsWow64Process(nint process, out bool wow64);

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int infoClass, ref ProcessBasicInformation info, int size, out int returned);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int infoClass, nint info, int size, out int returned);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CommandLineToArgvW(string commandLine, out int count);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);

    private const int ProcessCommandLineInformation = 60;

    /// <summary>
    /// The command line as the kernel copies it out of the process (<c>ProcessCommandLineInformation</c>, Windows 8.1+): no
    /// memory of the process is read, so it needs no more than the right to ask, and a 32-bit process answers too.
    /// </summary>
    public IReadOnlyList<string>? ArgvOf(int pid)
    {
        if (pid <= 0 || !OperatingSystem.IsWindows()) return null;
        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == 0) return null;
        nint buffer = 0, words = 0;
        try
        {
            // A UNICODE_STRING (at most 32767 characters) followed by its text.
            const int size = 16 + MaxPathBytes + 2;
            buffer = Marshal.AllocHGlobal(size);
            if (NtQueryInformationProcess(process, ProcessCommandLineInformation, buffer, size, out _) != 0) return null;
            var bytes = (ushort)Marshal.ReadInt16(buffer);
            var text = Marshal.ReadIntPtr(buffer, nint.Size == 8 ? 8 : 4);
            if (bytes < 2 || text == 0) return null;
            var line = Marshal.PtrToStringUni(text, bytes / 2);
            if (string.IsNullOrWhiteSpace(line)) return null;
            words = CommandLineToArgvW(line, out var count);
            if (words == 0 || count <= 0) return null;
            var argv = new string[count];
            for (var i = 0; i < count; i++) argv[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(words, i * nint.Size)) ?? "";
            return argv;
        }
        catch (Exception) { return null; }
        finally
        {
            if (words != 0) LocalFree(words);
            if (buffer != 0) Marshal.FreeHGlobal(buffer);
            CloseHandle(process);
        }
    }

    public string? CwdOf(int pid)
    {
        if (pid <= 0 || !OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return null;
        var process = OpenProcess(ProcessQueryLimitedInformation | ProcessVmRead, false, pid);
        if (process == 0) return null;
        try
        {
            if (!IsWow64Process(process, out var wow64) || wow64) return null;
            var info = new ProcessBasicInformation();
            if (NtQueryInformationProcess(process, 0, ref info, Marshal.SizeOf<ProcessBasicInformation>(), out _) != 0
                || info.PebBaseAddress == 0) return null;
            return ReadCurrentDirectory((address, into) => Read(process, address, into), info.PebBaseAddress);
        }
        catch (Exception) { return null; }
        finally { CloseHandle(process); }
    }

    public int? ForegroundChildOf(int rootPid)
    {
        if (rootPid <= 0 || !OperatingSystem.IsWindows()) return null;
        var rootStarted = StartedAt(rootPid);
        if (rootStarted is null) return null;
        // The daemon's shared snapshot (at most one a second for every terminal), not one of its own per terminal: a
        // Toolhelp snapshot is kernel time in proportion to every process on the machine, and each terminal took one.
        int? newest = null;
        long newestAt = long.MinValue;
        var seen = 0;
        foreach (var entry in AgentProcessDetector.SharedSnapshot())
        {
            if (++seen > MaxSnapshotEntries) break;
            if (entry.ParentPid != rootPid || IsConsoleHost(entry.Name)) continue;
            // A parent id outlives its parent: a child created before the shell is another process's, reused.
            if (StartedAt(entry.Pid) is not { } at || at < rootStarted.Value || at <= newestAt) continue;
            newest = entry.Pid;
            newestAt = at;
        }
        return newest;
    }

    /// <summary>ConPTY's own host is no program of the user's.</summary>
    private static bool IsConsoleHost(string? exe) =>
        exe is not null && (exe.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase) || exe.Equals("OpenConsole.exe", StringComparison.OrdinalIgnoreCase));

    private static long? StartedAt(int pid)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == 0) return null;
        try { return GetProcessTimes(process, out var creation, out _, out _, out _) ? creation : null; }
        finally { CloseHandle(process); }
    }

    /// <summary>
    /// The current directory the PEB at <paramref name="peb"/> leads to, or null when what was read cannot be trusted.
    /// <para>
    /// A process still starting is moving its parameters: its <c>ntdll</c> copies the block the creator wrote onto the
    /// new heap, points the PEB at the copy and frees the old block. A reader holding the old address then reads
    /// whatever the memory became, and every read still succeeds. So the PEB must still name the same block after
    /// the string was read, and what was read must have the shape of a current directory.
    /// </para>
    /// </summary>
    internal static string? ReadCurrentDirectory(Func<nint, byte[], bool> read, nint peb)
    {
        if (ReadPointer(read, peb + PebProcessParametersOffset) is not { } parameters || parameters == 0) return null;
        // UNICODE_STRING: USHORT Length, USHORT MaximumLength, (padding), PWSTR Buffer.
        var header = new byte[16];
        if (!read(parameters + ParametersCurrentDirectoryOffset, header)) return null;
        var length = BitConverter.ToUInt16(header, 0);
        var maximum = BitConverter.ToUInt16(header, 2);
        var text = (nint)BitConverter.ToInt64(header, 8);
        if (length is 0 or > MaxPathBytes || length % 2 != 0 || maximum < length || text == 0) return null;
        var chars = new byte[length];
        if (!read(text, chars)) return null;
        if (ReadPointer(read, peb + PebProcessParametersOffset) != parameters) return null;
        var path = System.Text.Encoding.Unicode.GetString(chars);
        if (!IsCurrentDirectory(path)) return null;
        // The PEB keeps "C:\work\repo\" with its separator; a root keeps it.
        return path.Length > 3 ? path.TrimEnd('\\') : path;
    }

    /// <summary>
    /// Windows keeps a current directory as a full path ("X:\…\" or "\\server\share\") that ends in a separator.
    /// Anything else was not one: a block reused under the reader, or a string caught half replaced.
    /// </summary>
    private static bool IsCurrentDirectory(string path)
    {
        var drive = path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';
        if (!(drive || path.StartsWith(@"\\", StringComparison.Ordinal)) || path[^1] != '\\') return false;
        foreach (var c in path)
            if (c < ' ' || c is '"' or '<' or '>' or '|') return false;
        return true;
    }

    private static nint? ReadPointer(Func<nint, byte[], bool> read, nint address)
    {
        var buffer = new byte[8];
        return read(address, buffer) ? (nint)BitConverter.ToInt64(buffer, 0) : null;
    }

    private static bool Read(nint process, nint address, byte[] into) =>
        ReadProcessMemory(process, address, into, into.Length, out var read) && read == into.Length;
}
