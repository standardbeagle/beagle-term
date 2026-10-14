using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;

namespace BeagleTerm.App;

/// <summary>
/// Simple append-only file logger for release-mode diagnostics.
/// Writes to %APPDATA%/BeagleTerm/debug.log (Windows) or ~/.local/share/beagle-term/debug.log (Linux).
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
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = false,
            SingleWriter = false,
        });

    /// <summary>
    /// How many past runs' logs to keep. Each process writes its OWN file, so this is a count of
    /// runs, not a size cap; ten covers "it broke a few restarts ago" without unbounded growth.
    /// </summary>
    private const int RetainedLogs = 10;

    static DiagnosticLog()
    {
        var dir = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BeagleTerm")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "beagle-term");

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

        PruneOldLogs(dir);

        try
        {
            File.WriteAllText(LogPath,
                $"=== BeagleTerm started {DateTime.UtcNow:O} pid={Environment.ProcessId} " +
                $"exe={Environment.ProcessPath} ==={Environment.NewLine}");
        }
        catch { /* best effort */ }

        _ = Task.Run(ConsumeAsync);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushOnExit();
    }

    /// <summary>
    /// Keeps the newest <see cref="RetainedLogs"/> logs and deletes the rest. Ordering is by write
    /// time, so a file a LIVE process is still appending to sorts newest and is never a deletion
    /// candidate while more than a handful of instances would have to be running to reach it.
    /// A file held open elsewhere simply fails to delete, which is fine — this is housekeeping.
    /// </summary>
    private static void PruneOldLogs(string dir)
    {
        try
        {
            var stale = new DirectoryInfo(dir)
                .GetFiles("debug-*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(RetainedLogs);

            foreach (var file in stale)
            {
                try { file.Delete(); } catch { /* in use by another instance, or gone */ }
            }
        }
        catch { /* best effort — logging must never stop the app starting */ }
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
        try { File.AppendAllText(LogPath, sb.ToString()); }
        catch { /* best effort */ }
    }

    internal static void Log(string message, [CallerMemberName] string? caller = null)
    {
        var line = $"[{DateTime.UtcNow:HH:mm:ss.fff}] [{caller}] {message}{Environment.NewLine}";
        // Non-blocking enqueue: returns false (drops the line) only when the queue is saturated.
        Queue.Writer.TryWrite(line);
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

                if (sb.Length > 0)
                {
                    try { File.AppendAllText(LogPath, sb.ToString()); }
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
            try { File.AppendAllText(LogPath, sb.ToString()); }
            catch { /* best effort */ }
        }
    }
}
