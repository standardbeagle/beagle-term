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

    static DiagnosticLog()
    {
        var dir = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BeagleTerm")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "beagle-term");

        Directory.CreateDirectory(dir);
        LogPath = Path.Combine(dir, "debug.log");

        // Roll the previous run aside instead of truncating it.
        //
        // The truncate-on-startup it replaced destroyed the evidence for the failure you had just
        // hit: the natural response to a broken session is to restart the app, and restarting is
        // what erased the log. Twice in one debugging session the only record of a reported bug
        // was already gone by the time anyone looked. One generation back is enough — the failing
        // run is almost always the one before the restart — and it costs one file.
        try
        {
            if (File.Exists(LogPath))
                File.Move(LogPath, Path.Combine(dir, "debug.prev.log"), overwrite: true);
        }
        catch { /* best effort — a locked previous log must not stop the app starting */ }

        try { File.WriteAllText(LogPath, $"=== BeagleTerm started {DateTime.UtcNow:O} ==={Environment.NewLine}"); }
        catch { /* best effort */ }

        _ = Task.Run(ConsumeAsync);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushOnExit();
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
