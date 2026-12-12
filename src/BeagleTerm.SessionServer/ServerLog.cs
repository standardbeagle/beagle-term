using System.Runtime.CompilerServices;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Append-only file logger for the session server daemon.
///
/// <para>
/// Writes to <c>server.log</c> in the instance's own server directory
/// (<see cref="BeagleTermPaths.ServerDirNameFor"/>): <c>~/.beagle-term/server.log</c> for the
/// default instance, <c>~/.beagle-term-&lt;instance&gt;/server.log</c> for a named one
/// (<c>BEAGLETERM_INSTANCE</c>) — on a WSL/SSH host, the directory the instance is deployed into.
/// Two instances used to share one file, so starting an <c>e2e</c> daemon truncated the log of
/// the daemon a user was about to send us; then a named instance's file was
/// <c>~/.beagle-term/server-&lt;instance&gt;.log</c>, inside the DEFAULT instance's directory, so a
/// default-instance WSL redeploy (which replaced that directory) deleted it.
/// <see cref="PathOverrideEnvVar"/> replaces the whole
/// path: the test host points it at a temp directory, because every test that touched the
/// daemon used to write a "session-server started" banner into the developer's REAL log and
/// hold that file open for the run.
/// </para>
/// <para>
/// One <see cref="StreamWriter"/> is held open for the process and flushed per line — the
/// previous open/append/close per line cost a file open under a global lock for every message,
/// including PowerShellHost's per-stage timings. The file is rotated once it reaches
/// <see cref="MaxBytes"/>: the current file becomes <c>.1</c> (replacing any previous backup)
/// and a fresh one is started, so the log is bounded without ever being emptied underneath an
/// investigation. Daemon restarts append with a banner rather than truncating.
/// </para>
/// <para>
/// A rotation can fail — on Windows another process holding the file refuses the move. That
/// used to be retried on EVERY subsequent line, so an oversized file held open by a second
/// daemon of the same instance cost a failed <c>File.Move</c> per log call for as long as it
/// was held. <see cref="RotateBackoff"/> records the failure once, keeps appending to the
/// current file, and only retries after a cooldown or once the file has grown by another
/// <see cref="MaxBytes"/>.
/// </para>
/// </summary>
internal static class ServerLog
{
    /// <summary>Rotate once the current file reaches this size. One backup is kept.</summary>
    internal const long MaxBytes = 5L * 1024 * 1024;

    /// <summary>
    /// Absolute path of the log file, overriding the instance-derived default. Set by the test
    /// host; also useful for pointing a daemon's log somewhere specific when debugging.
    /// </summary>
    internal const string PathOverrideEnvVar = "BEAGLE_SERVER_LOG";

    /// <summary>How long a failed rotation is left alone before the move is tried again.</summary>
    internal static readonly TimeSpan RotateRetryCooldown = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The most the current file may hold while rotation keeps failing. Past it, lines are
    /// dropped (with one note saying so) until a rotation succeeds: the backoff keeps appending
    /// to an oversized file on purpose, but "on purpose" still needs a ceiling, or a file some
    /// other process holds open grows until the disk is full.
    /// </summary>
    internal const long HardCapBytes = 4 * MaxBytes;

    // Nullable: if the log directory can't be created (bad/unset HOME), LogPath stays
    // null and Log() degrades to a no-op rather than throwing TypeInitializationException
    // on first use — which previously killed the daemon before server.log ever existed.
    private static readonly string? LogPath;
    private static readonly object Lock = new();
    private static StreamWriter? _writer;
    private static readonly RotateBackoff Backoff = new(RotateRetryCooldown, MaxBytes);

    // Skips writes while the log's filesystem is below the free-space floor (DiskSpaceGuard).
    private static readonly DiskSpaceGuard? DiskGuard;
    private static bool _hardCapNoted;

    /// <summary>Test seam: everything this process has written to its log file so far ("" without one).</summary>
    internal static string ReadAllForTests()
    {
        if (LogPath is null) return "";
        lock (Lock)
        {
            try { _writer?.Flush(); } catch (IOException) { } catch (ObjectDisposedException) { }
        }
        try
        {
            using var stream = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (IOException) { return ""; }
    }

    static ServerLog()
    {
        try
        {
            LogPath = ResolveLogPath(
                Environment.GetEnvironmentVariable(PathOverrideEnvVar),
                BeagleTermPaths.InstanceName,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            DiskGuard = new DiskSpaceGuard(LogPath, DiskSpaceGuard.FloorFromEnvironment(), "daemon log writes");
        }
        catch
        {
            // Only an unusable PATH disables logging (bad/unset HOME): never let log init crash
            // the daemon. Everything past this point is best-effort per line, not per lifetime.
            LogPath = null;
            _writer = null;
            return;
        }

        // The startup rotation and first open are deliberately OUTSIDE the try above. They used
        // to share it, so a failed File.Move — on Windows, a tail, an editor or a second daemon
        // holding a 5 MB server.log — nulled LogPath and silenced the daemon for its whole
        // life, worst of all exactly when someone was tailing the log to debug it. A failed
        // rotation is now what it is in steady state: recorded in the backoff, retried later,
        // and appended past in the meantime.
        _writer = OpenForStartup(LogPath, Backoff, DateTime.UtcNow);
        try
        {
            _writer?.Write(
                $"=== session-server started {DateTime.UtcNow:O} pid={Environment.ProcessId} instance={BeagleTermPaths.InstanceName} ==={Environment.NewLine}");
        }
        catch
        {
            try { _writer?.Dispose(); } catch { /* best effort */ }
            _writer = null; // Log() reopens on the next line
        }
    }

    /// <summary>
    /// Rotates <paramref name="path"/> if it is oversized and opens it for appending. Neither
    /// step is allowed to fail the other: a rotation that cannot move the file (another process
    /// holds it) is recorded in <paramref name="backoff"/> and the oversized file is opened as
    /// is; an open that fails returns null so <see cref="Log"/> retries on its next line.
    /// </summary>
    internal static StreamWriter? OpenForStartup(string path, RotateBackoff backoff, DateTime now)
    {
        try
        {
            RotateIfOversized(path, MaxBytes);
            backoff.RecordSuccess();
        }
        catch
        {
            long position = 0;
            try { position = new FileInfo(path).Length; } catch { /* unknown size: retry on cooldown */ }
            backoff.RecordFailure(now, position);
        }

        try { return Open(path); }
        catch { return null; }
    }

    /// <summary>
    /// The file this process logs to: the <see cref="PathOverrideEnvVar"/> value when set (made
    /// absolute), otherwise <c>&lt;home&gt;/&lt;ServerDirNameFor(instance)&gt;/server.log</c> — the path
    /// <c>RemoteHostLayout.ServerLogPath</c> names to host scripts. Pure, so it can be pinned without
    /// touching the static state.
    /// </summary>
    /// <summary>The directory the daemon's log is in (per instance), or null when logging is off.</summary>
    internal static string? LogDirectory => LogPath is null ? null : Path.GetDirectoryName(LogPath);

    internal static string ResolveLogPath(string? overridePath, string? instanceName, string homeDirectory)
        => BeagleTermPaths.ServerLogPathFor(overridePath, instanceName, homeDirectory, PathSettings.Current);

    /// <summary>
    /// Moves <paramref name="path"/> to <c>path.1</c> (replacing an existing backup) once it has
    /// reached <paramref name="maxBytes"/>. Returns whether a rotation happened. Callers hold no
    /// open handle on the file when they call this.
    /// </summary>
    internal static bool RotateIfOversized(string path, long maxBytes)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < maxBytes) return false;

        File.Move(path, path + ".1", overwrite: true);
        return true;
    }

    /// <summary>
    /// True when a line must be dropped rather than appended: the file is at
    /// <see cref="HardCapBytes"/> and the backoff says a rotation is not due, so writing would
    /// only grow a file nothing can rotate. With no failure on record the line is written and
    /// the normal rotation runs after it.
    /// </summary>
    internal static bool ExceedsHardCap(long length, RotateBackoff backoff, DateTime now)
        => length >= HardCapBytes && !backoff.ShouldAttempt(now, length);

    internal static StreamWriter Open(string path)
    {
        // Shared read so a user can tail the live log; shared write so a second process of the
        // same instance (a test host beside a dev daemon) can still open it rather than crash
        // its own logging.
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);
        return new StreamWriter(stream) { AutoFlush = true };
    }

    /// <summary>
    /// Appends one line and returns the file length afterwards.
    ///
    /// <para>
    /// The seek is load bearing on Windows. <c>FileMode.Append</c> there is NOT <c>O_APPEND</c>:
    /// the stream seeks to the end once at open and then writes at its own tracked position, so
    /// with the handle held for the daemon's lifetime, two daemons of the same instance (the
    /// E2E restart overlap, a stale daemon from another checkout) overwrite each other's lines
    /// — A's write lands over whatever B appended since A last wrote. The old per-line
    /// <c>AppendAllText</c> re-seeked implicitly; this does it explicitly.
    /// </para>
    /// </summary>
    internal static long WriteLine(StreamWriter writer, string line)
    {
        // AutoFlush is on, so nothing is buffered in the writer across calls and the seek moves
        // the real file position. Seeking to End is always past the append origin, which is the
        // only seek an Append-mode stream allows.
        writer.BaseStream.Seek(0, SeekOrigin.End);
        writer.Write(line); // AutoFlush: the line is on disk before this returns
        return writer.BaseStream.Position;
    }

    internal static void Log(string message, [CallerMemberName] string? caller = null)
    {
        if (LogPath is null) return;

        var line = $"[{DateTime.UtcNow:HH:mm:ss.fff}] [{caller}] {message}{Environment.NewLine}";
        lock (Lock)
        {
            try
            {
                if (DiskGuard is { } guard)
                {
                    var room = guard.HasRoom(out var transition);
                    if (transition is not null)
                    {
                        // The one line that says why the log goes quiet (or comes back): small,
                        // and the only write made while the disk is short.
                        _writer ??= Open(LogPath);
                        WriteLine(_writer, $"[{DateTime.UtcNow:HH:mm:ss.fff}] [DiskSpace] {transition}{Environment.NewLine}");
                    }
                    if (!room) return;
                }

                _writer ??= Open(LogPath);
                var length = _writer.BaseStream.Length;
                if (ExceedsHardCap(length, Backoff, DateTime.UtcNow))
                {
                    if (!_hardCapNoted)
                    {
                        _hardCapNoted = true;
                        WriteLine(_writer,
                            $"[{DateTime.UtcNow:HH:mm:ss.fff}] [Rotate] log is {length} bytes and cannot be rotated; " +
                            $"dropping lines until a rotation succeeds (cap {HardCapBytes}){Environment.NewLine}");
                    }
                    return;
                }
                var position = WriteLine(_writer, line);
                if (position >= MaxBytes && Backoff.ShouldAttempt(DateTime.UtcNow, position))
                    Rotate(position);
            }
            catch
            {
                // Best effort. A failed write or rotation must not take the daemon down; the
                // next Log() reopens the writer if it was lost. Dispose before dropping it, or
                // every fault leaks one FileStream handle until GC.
                try { _writer?.Dispose(); } catch { /* best effort */ }
                _writer = null;
            }
        }
    }

    /// <summary>Closes the current file, moves it to the backup slot, and starts a fresh one.</summary>
    private static void Rotate(long position)
    {
        _writer?.Dispose();
        _writer = null;
        try
        {
            RotateIfOversized(LogPath!, MaxBytes);
            Backoff.RecordSuccess();
            _hardCapNoted = false;
        }
        catch (Exception ex)
        {
            // Another process still holds the file (Windows refuses the move). Keep appending
            // to the oversized file rather than dropping log lines, and do not try again on the
            // very next line: the failure is recorded ONCE, and the retry waits for the cooldown
            // or for the file to grow by another MaxBytes.
            var firstFailure = Backoff.RecordFailure(DateTime.UtcNow, position);
            _writer = Open(LogPath!);
            if (firstFailure)
            {
                _writer.Write(
                    $"[{DateTime.UtcNow:HH:mm:ss.fff}] [Rotate] log rotation failed ({ex.GetType().Name}: {ex.Message}); " +
                    $"continuing in the oversized file, retrying after {RotateRetryCooldown.TotalSeconds:F0}s or +{MaxBytes} bytes{Environment.NewLine}");
            }
            return;
        }
        _writer = Open(LogPath!);
    }

    /// <summary>
    /// Decides when a rotation that failed is worth trying again. Pure state machine, so the
    /// policy is testable without a 5 MB file or a second process holding it open.
    /// </summary>
    internal sealed class RotateBackoff
    {
        private readonly TimeSpan _cooldown;
        private readonly long _growth;
        private DateTime? _failedAt;
        private long _failedAtPosition;

        internal RotateBackoff(TimeSpan cooldown, long growth)
        {
            _cooldown = cooldown;
            _growth = growth;
        }

        /// <summary>True while a failure is on record and neither retry condition has been met.</summary>
        internal bool IsBackingOff => _failedAt is not null;

        /// <summary>
        /// Whether a rotation should be attempted now. Always true with no failure on record;
        /// after one, true once <paramref name="now"/> is past the cooldown or the file has
        /// grown by the growth threshold since the failure.
        /// </summary>
        internal bool ShouldAttempt(DateTime now, long position)
        {
            if (_failedAt is not { } failedAt) return true;
            return now - failedAt >= _cooldown || position - _failedAtPosition >= _growth;
        }

        /// <summary>Records a failed attempt. Returns true if this is the FIRST failure of the current streak.</summary>
        internal bool RecordFailure(DateTime now, long position)
        {
            var first = _failedAt is null;
            _failedAt = now;
            _failedAtPosition = position;
            return first;
        }

        /// <summary>A rotation succeeded; the next failure is news again.</summary>
        internal void RecordSuccess() => _failedAt = null;
    }
}
