using BeagleTerm.Utilities;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;

namespace BeagleTerm.App;

/// <summary>
/// Simple append-only file logger for release-mode diagnostics.
/// Writes one <c>debug-&lt;stamp&gt;-&lt;pid&gt;.log</c> per process under %LOCALAPPDATA%\beagle-term\logs (Windows) or
/// ~/.local/share/beagle-term (Linux) for the default instance, and under <c>instances/&lt;name&gt;</c>
/// there for a named one (see <see cref="DirectoryFor"/>).
///
/// Writes are enqueued to a bounded channel and drained by a single background task that
/// batch-appends them. Callers never pay a synchronous open/write/flush/close round-trip or
/// contend on a global lock — this used to be a per-keystroke cost on the PTY message path
/// (132 call sites shared one lock). Under sustained overload the queue drops new lines rather
/// than stalling the caller; diagnostics tolerate loss, the hot path does not tolerate latency.
/// </summary>
internal static class DiagnosticLog
{
    private static readonly string LogPath;

    // SingleReader is false so the ProcessExit drain can also pull from the queue without
    // racing the background consumer (the channel serializes reads internally).
    private static readonly Channel<string> Queue = Channel.CreateBounded<string>(
        new BoundedChannelOptions(8192)
        {
            // Wait, not DropWrite: in a Drop mode TryWrite reports success for the line it drops, so
            // a drop could not be counted. Nothing ever waits — only TryWrite is called, and with
            // Wait it returns false when the queue is full.
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false,
        });

    /// <summary>
    /// The newest logs kept up to <see cref="MaxAge"/>; past them the shorter <see cref="RetainedAge"/> and
    /// <see cref="RetainedBytes"/> hold. Each process writes its OWN file, so this is about a count of runs.
    /// </summary>
    internal const int RetainedLogs = 10;

    /// <summary>
    /// Logs younger than this are kept beyond <see cref="RetainedLogs"/>. Ten runs was the whole
    /// rule, and a day of restarts (an update, a few relaunches) rotated out the run that froze
    /// three days earlier — its <c>[UiProbe]</c> stall lines were the evidence, and they are small.
    /// </summary>
    internal static readonly TimeSpan RetainedAge = TimeSpan.FromDays(7);

    /// <summary>No log is kept longer than this after its last line, the newest ones included.</summary>
    internal static readonly TimeSpan MaxAge = TimeSpan.FromDays(21);

    /// <summary>
    /// A running window ends its file after this and starts a new one, or a window left open would keep its first lines
    /// for good. With <see cref="MaxAge"/> and <see cref="AgeCheckEvery"/> no line gets to be four weeks old.
    /// </summary>
    internal static readonly TimeSpan CurrentFileAge = TimeSpan.FromDays(6);

    /// <summary>How often a running window looks for logs past their age.</summary>
    internal static readonly TimeSpan AgeCheckEvery = TimeSpan.FromHours(6);

    /// <summary>Held while this process's file is written or moved, so no line goes missing between the two.</summary>
    private static readonly object FileLock = new();

    private static DateTime _began = DateTime.UtcNow;
    private static readonly Timer AgeCheck;

    /// <summary>The ceiling on what the kept logs may hold together; oldest go first past it.</summary>
    internal const long RetainedBytes = 64L * 1024 * 1024;

    private static long _dropped;

    /// <summary>
    /// Points the log at a directory of the caller's choosing. The test assembly sets it (from a
    /// module initializer) so no test host ever writes the user's real log directory — they used
    /// to, from every agent worktree, and their files rotated the app's own logs out of the
    /// ten-file retention.
    /// </summary>
    internal const string DirectoryOverrideEnvVar = "BEAGLE_DEBUG_LOG_DIR";

    /// <summary>
    /// The log directory for <paramref name="instance"/>. The default instance logs in
    /// <c>%LOCALAPPDATA%\beagle-term\logs</c> (<c>~/.local/share/beagle-term</c>); a named instance (the dev backend is <c>dev</c>, E2E is <c>e2e</c>) logs under
    /// <c>instances\&lt;name&gt;</c> beside it, so a dev session's logs never rotate the installed
    /// app's out of the retention window and "which build wrote this?" has an answer.
    /// <paramref name="overrideDir"/>, when set, wins outright.
    /// </summary>
    internal static string DirectoryFor(string? instance, string? overrideDir)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir)) return overrideDir;
        return Utilities.BeagleTermPaths.LogDirectoryFor(instance, Utilities.PathSettings.Current);
    }

    static DiagnosticLog()
    {
        var overrideDir = Environment.GetEnvironmentVariable(DirectoryOverrideEnvVar);
        var dir = DirectoryFor(Utilities.BeagleTermPaths.InstanceName, overrideDir);
        // An earlier build's folder: nothing is written there, and its logs still go by the same rule.
        var former = string.IsNullOrWhiteSpace(overrideDir)
            ? Utilities.BeagleTermPaths.FormerLogDirectoryFor(Utilities.BeagleTermPaths.InstanceName, Utilities.PathSettings.Current)
            : null;

        Directory.CreateDirectory(dir);

        // ONE FILE PER PROCESS, named by start time and pid.
        //
        // Every instance used to write to a single "debug.log", opened by path on each flush. Two
        // BeagleTerm processes are entirely normal — an installed app alongside a dev build, or
        // two windows — and the consequences were bad in both directions: their lines interleaved
        // into one file with nothing to tell them apart, and whichever started LAST truncated (and
        // later rotated) the log of the one already running, mid-session.
        //
        // The reader then sees a fresh "BeagleTerm started" header partway through and concludes
        // the app restarted. It had not; a second process had started. Real evidence was destroyed
        // repeatedly this way, and a continuously-open session looked like a series of short ones.
        //
        // A per-process file cannot be clobbered by another instance, and it spans that instance's
        // whole lifetime, so "how long has this session been up" is answerable from the file.
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        LogPath = Path.Combine(dir, $"debug-{stamp}-{Environment.ProcessId}.log");

        PruneOldLogs(dir, LogPath, DateTime.UtcNow);
        // Never waited for: that folder may be on a share that does not answer, which is why the logs left it.
        if (former is not null) _ = Task.Run(() => PruneOldLogs(former, LogPath, DateTime.UtcNow));

        try
        {
            File.WriteAllText(LogPath,
                $"=== BeagleTerm started {DateTime.UtcNow:O} pid={Environment.ProcessId} " +
                $"exe={Environment.ProcessPath} ==={Environment.NewLine}");
        }
        catch { /* best effort */ }

        _ = Task.Run(ConsumeAsync);
        AgeCheck = new Timer(CallbackGuard.ForTimer("debug log age check", m => DiagnosticLog.Log(m), () =>
        {
            lock (FileLock) _began = KeepWithinAge(LogPath, _began, DateTime.UtcNow);
            if (former is not null) PruneOldLogs(former, LogPath, DateTime.UtcNow);
        }), null, AgeCheckEvery, AgeCheckEvery);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushOnExit();
    }

    /// <summary>
    /// The age bound for a running window: moves a current file that <paramref name="began"/> too long ago to a name of
    /// its own (<c>debug-&lt;stamp&gt;-&lt;pid&gt;-until-&lt;stamp&gt;.log</c>; the current file keeps its name, which crash
    /// reports point at), then deletes the logs past their age. Returns when the current file began. A move that is
    /// refused (Windows: a program holds the file) is tried again at the next check, and the log goes on meanwhile.
    /// </summary>
    internal static DateTime KeepWithinAge(string path, DateTime began, DateTime now)
    {
        var dir = Path.GetDirectoryName(path)!;
        if (now - began > CurrentFileAge)
        {
            try
            {
                var ended = $"{Path.GetFileNameWithoutExtension(path)}-until-{now.ToLocalTime():yyyyMMdd-HHmmss}.log";
                if (File.Exists(path)) File.Move(path, Path.Combine(dir, ended));
                began = now;
                File.AppendAllText(path,
                    $"=== BeagleTerm log goes on {now:O} pid={Environment.ProcessId}; earlier lines: {ended} ==={Environment.NewLine}");
            }
            catch { /* the next check tries again */ }
        }
        PruneOldLogs(dir, path, now);
        return began;
    }

    /// <summary>
    /// Deletes what <see cref="LogsToPrune"/> names, never <paramref name="current"/>. Another live window's file is not
    /// at risk: that window starts a new one long before <see cref="MaxAge"/>, and ordering is by write time.
    /// A file held open elsewhere simply fails to delete, which is fine — this is housekeeping.
    /// </summary>
    internal static void PruneOldLogs(string dir, string current, DateTime now, string pattern = "debug-*.log")
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            var files = new DirectoryInfo(dir).GetFiles(pattern)
                .Where(f => f.FullName != current)
                .Select(f => (f.FullName, f.LastWriteTimeUtc, f.Length));
            foreach (var path in LogsToPrune(files, now))
            {
                try { File.Delete(path); } catch { /* in use by another instance, or gone */ }
            }
        }
        catch { /* best effort — logging must never stop the app starting */ }
    }

    /// <summary>
    /// Which logs to delete, newest first considered: every log older than <see cref="MaxAge"/>; of the
    /// others the <see cref="RetainedLogs"/> newest are kept, and past them a log is kept while it is
    /// younger than <see cref="RetainedAge"/> and the kept set stays under <see cref="RetainedBytes"/>.
    /// Pure, so the rule is testable.
    /// </summary>
    internal static IEnumerable<string> LogsToPrune(
        IEnumerable<(string Path, DateTime LastWriteUtc, long Bytes)> logs, DateTime nowUtc)
    {
        long kept = 0;
        var index = 0;
        foreach (var log in logs.OrderByDescending(l => l.LastWriteUtc))
        {
            var age = nowUtc - log.LastWriteUtc;
            var keep = age <= MaxAge
                && (index < RetainedLogs || (age < RetainedAge && kept + log.Bytes <= RetainedBytes));
            index++;
            if (keep) kept += log.Bytes;
            else yield return log.Path;
        }
    }

    /// <summary>This process's log file — what a crash report quotes and points at.</summary>
    internal static string CurrentPath => LogPath;

    /// <summary>
    /// Writes out everything queued, synchronously. For a crash report, which quotes the tail of
    /// this file and must see the lines leading up to the failure. Never throws.
    /// </summary>
    internal static void FlushNow()
    {
        var sb = new StringBuilder();
        while (Queue.Reader.TryRead(out var line))
            sb.Append(line);
        if (sb.Length == 0) return;
        try { lock (FileLock) File.AppendAllText(LogPath, sb.ToString()); }
        catch { /* best effort */ }
    }

    internal static void Log(string message, [CallerMemberName] string? caller = null)
    {
        var line = $"[{DateTime.UtcNow:HH:mm:ss.fff}] [{caller}] {message}{Environment.NewLine}";
        // Non-blocking enqueue: returns false (drops the line) only when the queue is saturated,
        // and the writer then says how many went.
        if (!Queue.Writer.TryWrite(line)) Interlocked.Increment(ref _dropped);
    }

    private static async Task ConsumeAsync()
    {
        var reader = Queue.Reader;
        var sb = new StringBuilder();
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                sb.Clear();
                // Coalesce everything currently queued into one append to amortize file I/O
                // under bursts (e.g. a flood of pty/workspace messages).
                while (reader.TryRead(out var line))
                    sb.Append(line);

                var dropped = Interlocked.Exchange(ref _dropped, 0);
                if (dropped > 0)
                    sb.Append($"[{DateTime.UtcNow:HH:mm:ss.fff}] [LogQueue] {dropped} line(s) dropped: the log could not keep up (a slow or busy disk){Environment.NewLine}");

                if (sb.Length > 0)
                {
                    try { lock (FileLock) File.AppendAllText(LogPath, sb.ToString()); }
                    catch { /* best effort */ }
                }
            }
        }
        catch { /* shutdown */ }
    }

    private static void FlushOnExit()
    {
        Queue.Writer.TryComplete();

        var sb = new StringBuilder();
        while (Queue.Reader.TryRead(out var line))
            sb.Append(line);

        if (sb.Length > 0)
        {
            try { lock (FileLock) File.AppendAllText(LogPath, sb.ToString()); }
            catch { /* best effort */ }
        }
    }
}
