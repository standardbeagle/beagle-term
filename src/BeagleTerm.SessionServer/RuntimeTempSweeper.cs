using System.Globalization;
using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace BeagleTerm.SessionServer;

/// <summary>The three kinds of per-process runtime endpoint a .NET/PowerShell process leaves in the temp directory.</summary>
internal enum RuntimeTempKind
{
    /// <summary><c>dotnet-diagnostic-&lt;pid&gt;-&lt;key&gt;-socket</c>: the diagnostics IPC socket.</summary>
    DiagnosticSocket,

    /// <summary><c>clr-debug-pipe-&lt;pid&gt;-&lt;key&gt;-in</c> / <c>-out</c>: the managed debugger transport.</summary>
    DebugPipe,

    /// <summary><c>CoreFxPipe_PSHost.&lt;hex&gt;.&lt;pid&gt;.&lt;appdomain&gt;.&lt;name&gt;</c>: PowerShell's Enter-PSHostProcess pipe.</summary>
    PowerShellHostPipe,
}

/// <summary>
/// One parsed entry name. <see cref="StartKey"/> is the runtime's "disambiguation key" — the
/// owning process's start time in clock ticks since boot (field 22 of <c>/proc/&lt;pid&gt;/stat</c>),
/// so a key that does not match the live process with that pid proves the entry is not its own.
/// Null for the PowerShell pipe, whose name carries no such key.
/// </summary>
internal readonly record struct RuntimeTempEntry(string Name, RuntimeTempKind Kind, int Pid, ulong? StartKey);

/// <summary>What an <c>lstat</c> said about an entry. Never follows a symlink.</summary>
internal enum RuntimeTempFileType { Other, Fifo, Socket, Symlink }

internal readonly record struct RuntimeTempStat(RuntimeTempFileType Type, uint Uid, DateTimeOffset ModifiedUtc);

/// <summary>
/// What <c>/proc</c> says about a pid. <see cref="Exists"/> false means there is no such process;
/// a process whose start could not be read is <c>Exists</c> with null start fields, and is never
/// judged stale on that basis.
/// </summary>
internal readonly record struct ProcessStart(bool Exists, ulong? StartTicks, DateTimeOffset? StartedAtUtc)
{
    public static readonly ProcessStart Gone = new(false, null, null);
}

internal enum RuntimeTempVerdict
{
    /// <summary>Belongs to the live process with that pid (or cannot be proven otherwise).</summary>
    Live,

    /// <summary>No process has that pid.</summary>
    NoProcess,

    /// <summary>A process has that pid, but its start time is not the one in the entry's name.</summary>
    KeyMismatch,

    /// <summary>A process has that pid, but the entry predates it: a reused pid's leftover.</summary>
    OlderThanProcess,
}

/// <summary>The host operations a sweep needs, so the decisions can be tested without a Linux box.</summary>
internal interface IRuntimeTempHost
{
    uint EffectiveUid { get; }

    /// <summary>Names (not paths) in <paramref name="directory"/> that might be runtime entries; no recursion.</summary>
    IEnumerable<string> ListCandidateNames(string directory);

    /// <summary><c>lstat</c> of the entry, or null when it is gone or cannot be read.</summary>
    RuntimeTempStat? Stat(string path);

    ProcessStart ReadProcessStart(int pid);

    bool TryDelete(string path);
}

/// <summary>The outcome of one sweep, for the summary log line.</summary>
internal sealed record RuntimeTempSweepResult(
    int Candidates, int Removed, int Live, int NotOurs, int FailedDeletes, bool Capped, TimeSpan Elapsed)
{
    public string Summary =>
        $"runtime temp sweep in {(long)Elapsed.TotalMilliseconds}ms: removed {Removed} stale of {Candidates} " +
        $"candidate(s); {Live} live, {NotOurs} skipped (this daemon's own, another user's, or not a pipe/socket)" +
        (FailedDeletes > 0 ? $", {FailedDeletes} could not be removed" : "") +
        (Capped ? "; stopped at its cap, the rest waits for the next daemon start" : "");
}

/// <summary>
/// Removes the per-process runtime endpoints that killed .NET processes of THIS app leave in the private
/// runtime temp directory (<see cref="BeagleTerm.Utilities.RuntimeTempDirectory"/>) on Linux, once, shortly
/// after the daemon starts. It lists no other directory: it used to list the shared <c>$TMPDIR</c> and delete
/// by name pattern, which made it depend on outside state and could remove another instance's or another
/// user's live endpoint. This app's processes are now launched with their <c>TMPDIR</c> pointing at the
/// private directory, so their leftovers land there.
///
/// <para>
/// <b>Known leftover, by choice.</b> Endpoints that daemons from before this change left in the shared
/// <c>$TMPDIR</c> are not removed by any later build: their names carry a pid and a start key, so finding
/// them means listing the shared directory, which is exactly what this stopped doing. They are bounded (no
/// new ones arrive there) and the OS's own temp cleanup, or a reboot where <c>/tmp</c> is tmpfs, takes them.
/// </para>
///
/// <para>
/// A clean exit removes <c>dotnet-diagnostic-*</c>, <c>clr-debug-pipe-*</c> and PowerShell's
/// <c>CoreFxPipe_PSHost.*</c>; a kill does not, and daemons here are killed as a matter of course.
/// They accumulate without bound — 3035 on one test distro from ~855 processes, which made
/// <c>Get-ChildItem /tmp</c> take 16s — and every user's <c>ls /tmp</c> pays for them. The remote
/// launch no longer creates the debugger FIFOs at all (<see cref="BeagleTerm.Utilities.DaemonLaunchEnvironment"/>);
/// the diagnostics socket is kept for <c>dotnet-dump</c>, and the PowerShell pipe has no switch, so
/// their leftovers — and every other .NET process's — are collected here.
/// </para>
/// <para>
/// <b>"Its pid is alive" does not make an entry live.</b> Pids are reused on every WSL boot, so a
/// leftover from before the reboot usually names a pid some new process now has. An entry is stale
/// when no process has its pid; or, for the two names that carry the runtime's disambiguation key
/// (the process's start in clock ticks since boot), when that key is not the live process's start;
/// or, for the PowerShell pipe, when it is older than the live process. "Older" is measured against
/// the mtime of that process's OWN keyed entry where one is present — both are file times written
/// by the same clock, so a wall clock that jumped (WSL resyncs it after the host sleeps, which moves
/// <c>btime</c>) cannot make a live pipe look old — and against the process's start computed from
/// <c>btime</c> otherwise, with <see cref="Slack"/> either way.
/// </para>
/// <para>
/// Conservative everywhere else: only FIFOs and sockets (never a regular file, directory or
/// symlink — <c>lstat</c>, never <c>stat</c>), only entries this uid owns, never this process's
/// own, never a pid whose start could not be read. Bounded by <see cref="MaxRemoved"/> and
/// <see cref="TimeBudget"/>; whatever is left waits for the next start. Lowest priority, after a
/// delay, never on a request path. <c>BEAGLE_RUNTIME_TEMP_SWEEP=off</c> switches it off.
/// </para>
/// <para>
/// One limit it cannot see past: a process in another pid namespace that shares this temp
/// directory (a container with <c>/tmp</c> bind-mounted, running as the same uid) has no entry in
/// this <c>/proc</c>, so its endpoints read as a dead process's. The cost is that process's
/// diagnostics/PSHost endpoints, never its work.
/// </para>
/// </summary>
internal static class RuntimeTempSweeper
{
    internal const string EnvVar = "BEAGLE_RUNTIME_TEMP_SWEEP";

    internal const string DiagnosticPrefix = "dotnet-diagnostic-";
    internal const string DebugPipePrefix = "clr-debug-pipe-";
    internal const string PowerShellHostPrefix = "CoreFxPipe_PSHost.";

    internal static readonly TimeSpan Slack = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan TimeBudget = TimeSpan.FromSeconds(20);
    internal const int MaxRemoved = 10_000;
    internal const int MaxCandidates = 50_000;

    internal static bool IsEnabled(string? value) =>
        !string.Equals(value?.Trim(), "off", StringComparison.OrdinalIgnoreCase);

    internal static bool HasKnownPrefix(ReadOnlySpan<char> name) =>
        name.StartsWith(DiagnosticPrefix, StringComparison.Ordinal) ||
        name.StartsWith(DebugPipePrefix, StringComparison.Ordinal) ||
        name.StartsWith(PowerShellHostPrefix, StringComparison.Ordinal);

    /// <summary>Parses an entry name; null for anything that is not exactly one of the three shapes.</summary>
    internal static RuntimeTempEntry? Parse(string name)
    {
        if (name.StartsWith(DiagnosticPrefix, StringComparison.Ordinal))
        {
            const string suffix = "-socket";
            if (!name.EndsWith(suffix, StringComparison.Ordinal)) return null;
            var body = name.AsSpan(DiagnosticPrefix.Length, name.Length - DiagnosticPrefix.Length - suffix.Length);
            return ParsePidAndKey(body, out var pid, out var key)
                ? new RuntimeTempEntry(name, RuntimeTempKind.DiagnosticSocket, pid, key)
                : null;
        }

        if (name.StartsWith(DebugPipePrefix, StringComparison.Ordinal))
        {
            var suffix = name.EndsWith("-in", StringComparison.Ordinal) ? 3
                : name.EndsWith("-out", StringComparison.Ordinal) ? 4
                : 0;
            if (suffix == 0) return null;
            var body = name.AsSpan(DebugPipePrefix.Length, name.Length - DebugPipePrefix.Length - suffix);
            return ParsePidAndKey(body, out var pid, out var key)
                ? new RuntimeTempEntry(name, RuntimeTempKind.DebugPipe, pid, key)
                : null;
        }

        if (name.StartsWith(PowerShellHostPrefix, StringComparison.Ordinal))
        {
            // <hex>.<pid>.<appdomain>.<process name>; the process name may itself contain dots.
            var parts = name[PowerShellHostPrefix.Length..].Split('.', 3);
            if (parts.Length < 3 || parts[0].Length == 0 || parts[2].Length == 0) return null;
            foreach (var c in parts[0])
                if (!char.IsAsciiHexDigit(c)) return null;
            return TryParsePid(parts[1], out var pid)
                ? new RuntimeTempEntry(name, RuntimeTempKind.PowerShellHostPipe, pid, null)
                : null;
        }

        return null;
    }

    private static bool ParsePidAndKey(ReadOnlySpan<char> body, out int pid, out ulong key)
    {
        pid = 0;
        key = 0;
        var dash = body.IndexOf('-');
        if (dash <= 0 || dash == body.Length - 1) return false;
        return TryParsePid(body[..dash], out pid) &&
               IsDigits(body[(dash + 1)..]) &&
               ulong.TryParse(body[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out key);
    }

    private static bool TryParsePid(ReadOnlySpan<char> s, out int pid)
    {
        pid = 0;
        return IsDigits(s) &&
               int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out pid) &&
               pid > 0;
    }

    private static bool IsDigits(ReadOnlySpan<char> s)
    {
        if (s.IsEmpty) return false;
        foreach (var c in s)
            if (!char.IsAsciiDigit(c)) return false;
        return true;
    }

    /// <summary>
    /// The decision for one entry, given what <c>/proc</c> says about its pid. A key of 0 is the
    /// runtime's "could not read my start time", so it proves nothing and falls through to age.
    /// </summary>
    /// <param name="anchorUtc">
    /// When the live process with this pid demonstrably started: the earliest mtime among its own
    /// keyed entries, else its start from <c>btime</c>, else null (then age cannot be judged).
    /// </param>
    internal static RuntimeTempVerdict Decide(
        RuntimeTempEntry entry, DateTimeOffset modifiedUtc, ProcessStart process, DateTimeOffset? anchorUtc)
    {
        if (!process.Exists) return RuntimeTempVerdict.NoProcess;

        if (entry.StartKey is { } key && key != 0)
        {
            if (process.StartTicks is not { } ticks) return RuntimeTempVerdict.Live;
            return key == ticks ? RuntimeTempVerdict.Live : RuntimeTempVerdict.KeyMismatch;
        }

        if (anchorUtc is not { } anchor) return RuntimeTempVerdict.Live;
        return modifiedUtc < anchor - Slack ? RuntimeTempVerdict.OlderThanProcess : RuntimeTempVerdict.Live;
    }

    /// <summary>
    /// One pass over <paramref name="directory"/>. Never throws for anything an entry or a pid can
    /// do; stops at <paramref name="maxRemoved"/> or <paramref name="budget"/>.
    /// </summary>
    internal static RuntimeTempSweepResult Sweep(
        string directory, IRuntimeTempHost host, int selfPid, TimeProvider? time = null,
        int maxRemoved = MaxRemoved, TimeSpan? budget = null)
    {
        time ??= TimeProvider.System;
        var limit = budget ?? TimeBudget;
        var started = time.GetTimestamp();
        bool OutOfTime() => time.GetElapsedTime(started) > limit;

        var candidates = 0;
        var notOurs = 0;
        var capped = false;
        var uid = host.EffectiveUid;
        var byPid = new Dictionary<int, List<(RuntimeTempEntry Entry, string Path, DateTimeOffset Modified)>>();

        foreach (var name in host.ListCandidateNames(directory))
        {
            if (Parse(name) is not { } entry) continue;
            if (candidates >= MaxCandidates || OutOfTime()) { capped = true; break; }
            candidates++;
            if (entry.Pid == selfPid) { notOurs++; continue; }

            var path = Path.Combine(directory, name);
            if (host.Stat(path) is not { } stat ||
                stat.Type is not (RuntimeTempFileType.Fifo or RuntimeTempFileType.Socket) ||
                stat.Uid != uid)
            {
                notOurs++;
                continue;
            }

            if (!byPid.TryGetValue(entry.Pid, out var list)) byPid[entry.Pid] = list = [];
            list.Add((entry, path, stat.ModifiedUtc));
        }

        var removed = 0;
        var live = 0;
        var failed = 0;
        foreach (var (pid, entries) in byPid)
        {
            if (OutOfTime() || removed >= maxRemoved) { capped = true; break; }

            var process = host.ReadProcessStart(pid);

            // The anchor for the PowerShell pipe (and key-less entries): the live process's own
            // keyed entries, proven its own by their key, written by the same clock as the pipe.
            DateTimeOffset? anchor = null;
            if (process.Exists && process.StartTicks is { } ticks)
            {
                foreach (var e in entries)
                    if (e.Entry.StartKey == ticks && (anchor is null || e.Modified < anchor)) anchor = e.Modified;
            }
            anchor ??= process.StartedAtUtc;

            foreach (var e in entries)
            {
                if (Decide(e.Entry, e.Modified, process, anchor) == RuntimeTempVerdict.Live)
                {
                    live++;
                    continue;
                }
                if (removed >= maxRemoved) { capped = true; break; }
                if (host.TryDelete(e.Path)) removed++;
                else failed++;
            }
        }

        return new RuntimeTempSweepResult(candidates, removed, live, notOurs, failed, capped, time.GetElapsedTime(started));
    }

    /// <summary>
    /// Runs one sweep of the private runtime temp directory (<see cref="RuntimeTempAdoption.Directory"/>) after
    /// <see cref="StartupDelay"/>, on a Lowest-priority background thread, and logs one summary line. Never the
    /// shared temp directory: with no private directory nothing is swept, and the log says why. Linux only;
    /// returns at once.
    /// </summary>
    public static void ScheduleAfterStartup()
    {
        if (!OperatingSystem.IsLinux() || !IsEnabled(Environment.GetEnvironmentVariable(EnvVar))) return;
        _ = Task.Delay(StartupDelay).ContinueWith(static _ =>
        {
            var thread = new Thread(RunOnce)
            {
                IsBackground = true,
                Priority = ThreadPriority.Lowest,
                Name = "runtime-temp-sweep",
            };
            thread.Start();
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>The one directory a sweep may list: the private runtime temp directory, or null.</summary>
    internal static string? SweepDirectory() => RuntimeTempAdoption.Directory;

    private static void RunOnce()
    {
        try
        {
            if (SweepDirectory() is not { } dir)
            {
                ServerLog.Log($"runtime temp sweep: nothing swept, there is no private runtime temp directory ({RuntimeTempAdoption.WhyNone})", "tmp-sweep");
                return;
            }
            var result = Sweep(dir, new LinuxRuntimeTempHost(), Environment.ProcessId);
            ServerLog.Log(result.Summary, "tmp-sweep");
        }
        catch (Exception ex)
        {
            try { ServerLog.Log($"runtime temp sweep skipped: {ex.GetType().Name}: {ex.Message}", "tmp-sweep"); }
            catch { /* best effort */ }
        }
    }
}

/// <summary>
/// The real host: <c>statx</c> (fixed layout on every architecture, unlike <c>struct stat</c>) with
/// <c>AT_SYMLINK_NOFOLLOW</c>, <c>/proc/&lt;pid&gt;/stat</c>, <c>/proc/stat</c>'s <c>btime</c>.
/// A host without <c>statx</c> (glibc &lt; 2.28) cannot prove ownership, so nothing is a candidate.
/// </summary>
internal sealed class LinuxRuntimeTempHost : IRuntimeTempHost
{
    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const uint StatxType = 0x1, StatxMode = 0x2, StatxUid = 0x8, StatxMtime = 0x40;
    private const uint Wanted = StatxType | StatxMode | StatxUid | StatxMtime;
    private const int ScClkTck = 2;

    private readonly Lazy<long?> _bootTimeSeconds = new(ReadBootTime);
    private readonly Lazy<long> _clockTicks = new(ReadClockTicks);
    private bool _statxUnavailable;

    public uint EffectiveUid => geteuid();

    public IEnumerable<string> ListCandidateNames(string directory)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
        };
        return new FileSystemEnumerable<string>(directory, static (ref FileSystemEntry e) => e.FileName.ToString(), options)
        {
            ShouldIncludePredicate = static (ref FileSystemEntry e) =>
                !e.IsDirectory && RuntimeTempSweeper.HasKnownPrefix(e.FileName),
        };
    }

    public RuntimeTempStat? Stat(string path)
    {
        if (_statxUnavailable) return null;
        var buf = new byte[256];
        try
        {
            if (statx(AtFdCwd, path, AtSymlinkNoFollow, Wanted, buf) != 0) return null;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            _statxUnavailable = true;
            return null;
        }

        var mask = BitConverter.ToUInt32(buf, 0);
        if ((mask & (StatxType | StatxUid | StatxMtime)) != (StatxType | StatxUid | StatxMtime)) return null;
        var uid = BitConverter.ToUInt32(buf, 20);
        var mode = BitConverter.ToUInt16(buf, 28);
        var mtimeSec = BitConverter.ToInt64(buf, 112);
        var mtimeNsec = BitConverter.ToUInt32(buf, 120);
        var type = (mode & 0xF000) switch
        {
            0x1000 => RuntimeTempFileType.Fifo,
            0xC000 => RuntimeTempFileType.Socket,
            0xA000 => RuntimeTempFileType.Symlink,
            _ => RuntimeTempFileType.Other,
        };
        var modified = DateTimeOffset.FromUnixTimeSeconds(mtimeSec).AddTicks(mtimeNsec / 100);
        return new RuntimeTempStat(type, uid, modified);
    }

    public ProcessStart ReadProcessStart(int pid)
    {
        string stat;
        try
        {
            stat = File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ProcessStart.Gone;
        }
        catch
        {
            // Anything else (a process exiting mid-read, a restricted /proc) proves nothing.
            return new ProcessStart(true, null, null);
        }

        if (ParseStartTicks(stat) is not { } ticks) return new ProcessStart(true, null, null);
        DateTimeOffset? at = _bootTimeSeconds.Value is { } btime
            ? DateTimeOffset.FromUnixTimeSeconds(btime).AddSeconds((double)ticks / _clockTicks.Value)
            : null;
        return new ProcessStart(true, ticks, at);
    }

    /// <summary>Field 22 (<c>starttime</c>) of <c>/proc/&lt;pid&gt;/stat</c>, counted after the LAST <c>)</c> — <c>comm</c> may contain spaces and parentheses.</summary>
    internal static ulong? ParseStartTicks(string stat)
    {
        var close = stat.LastIndexOf(')');
        if (close < 0) return null;
        // After ") " come fields 3.. ; starttime is field 22, i.e. the 20th from here.
        var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length >= 20 &&
               ulong.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            ? ticks
            : null;
    }

    /// <summary>The <c>btime</c> line of <c>/proc/stat</c>: boot time, seconds since the epoch.</summary>
    internal static long? ParseBootTime(string procStat)
    {
        foreach (var line in procStat.Split('\n'))
        {
            if (!line.StartsWith("btime ", StringComparison.Ordinal)) continue;
            return long.TryParse(line.AsSpan(6).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var b) ? b : null;
        }
        return null;
    }

    private static long? ReadBootTime()
    {
        try { return ParseBootTime(File.ReadAllText("/proc/stat")); }
        catch { return null; }
    }

    private static long ReadClockTicks()
    {
        try
        {
            var hz = sysconf(ScClkTck);
            return hz > 0 ? hz : 100;
        }
        catch
        {
            return 100;
        }
    }

    public bool TryDelete(string path)
    {
        try
        {
            File.Delete(path); // unlink(2): removes the entry itself, never a symlink's target
            return true;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("libc")]
    private static extern uint geteuid();

    [DllImport("libc")]
    private static extern nint sysconf(int name);

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, [Out] byte[] buffer);
}
