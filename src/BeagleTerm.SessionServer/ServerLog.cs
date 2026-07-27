using System.Runtime.CompilerServices;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Simple append-only file logger for the session server daemon.
/// Writes to ~/.beagle-term/server.log.
/// </summary>
internal static class ServerLog
{
    // Nullable: if the log directory can't be created (bad/unset HOME), LogPath stays
    // null and Log() degrades to a no-op rather than throwing TypeInitializationException
    // on first use — which previously killed the daemon before server.log ever existed.
    private static readonly string? LogPath;
    private static readonly object Lock = new();

    static ServerLog()
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".beagle-term");

            Directory.CreateDirectory(dir);
            LogPath = Path.Combine(dir, "server.log");

            // Truncate on startup so we only see the current daemon session
            File.WriteAllText(LogPath,
                $"=== session-server started {DateTime.UtcNow:O} pid={Environment.ProcessId} ==={Environment.NewLine}");
        }
        catch
        {
            // Logging is best-effort; never let log init crash the daemon.
            LogPath = null;
        }
    }

    internal static void Log(string message, [CallerMemberName] string? caller = null)
    {
        if (LogPath is null) return;

        var line = $"[{DateTime.UtcNow:HH:mm:ss.fff}] [{caller}] {message}{Environment.NewLine}";
        lock (Lock)
        {
            try { File.AppendAllText(LogPath, line); }
            catch { /* best effort */ }
        }
    }
}
