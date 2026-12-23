using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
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
/// <see cref="Log"/> never touches the disk. It formats the line and enqueues it on a bounded
/// channel; one dedicated writer thread drains the queue and appends everything queued in one
/// write and one flush. The log used to write and flush every line on the CALLER's thread inside
/// one process-wide lock, so when another process saturated the disk, a flush that took seconds
/// held every thread that logged — activity transitions, prompt closes, dispatch faults — and the
/// requests they were serving, and the window waiting on those replies froze. Under sustained
/// overload the queue drops new lines rather than stalling the caller, and the writer appends a
/// <c>[LogQueue] N line(s) dropped</c> note so the gap is visible. <see cref="Flush"/> (bounded)
/// runs at process exit and on an unhandled exception, so the lines leading up to a crash are on
/// disk — unless the disk itself is what is stuck, in which case exit is not held hostage to it.
/// </para>
/// <para>
/// One <see cref="StreamWriter"/> is held open for the process — the previous
/// open/append/close per line cost a file open for every message, including PowerShellHost's
/// per-stage timings. The file is rotated once it reaches
/// <see cref="MaxBytes"/>: every backup moves up one number (<c>.1</c> → <c>.2</c> …), the current
/// file becomes <c>.1</c>, the one past the bound is removed, and a fresh file is started — so the
/// log is bounded without ever being emptied underneath an investigation. Daemon restarts append
/// with a banner rather than truncating.
/// </para>
/// <para>
/// The bound is <see cref="Files"/> files of <see cref="MaxBytes"/> each (<see cref="BoundBytes"/>,
/// 100 MB by default; <see cref="FilesEnvVar"/> changes the count), and it is stated, never
/// silent: the start banner names it, and every rotation writes a <c>[Rotate]</c> line at the top
/// of the fresh file naming what moved, what was removed and the bound. It used to be ONE 5 MB
/// backup, which on a busy host was 27 minutes of history — nothing to read for a latency
/// question about the previous hour. Measured on a busy host, normal volume is ~10-30 MB a day,
/// so the default keeps several days, and still most of a day at the worst rate seen.
/// </para>
/// <para>
/// Age is a second bound (<see cref="Days"/>, 21 by default; <see cref="DaysEnvVar"/>): size alone kept a quiet
/// host's lines for years. A backup last written longer ago than that is removed, and a current file that began
/// more than <see cref="CurrentFileAge"/> ago is rotated so its lines can age at all; so a line is kept four
/// weeks at most, enough to trace a fault from the last few weeks. A file that does not say when it began (an older
/// build's) is rotated at the first check. Checked at start and every <see cref="AgeCheckEvery"/>, by the writer
/// thread, and written down like a rotation.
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
    /// <summary>Rotate once the current file reaches this size.</summary>
    internal const long MaxBytes = 10L * 1024 * 1024;

    /// <summary>
    /// Files the log keeps by default, the current one included: <c>server.log</c> and
    /// <c>server.log.1</c> … <c>server.log.9</c>, at most <see cref="BoundBytes"/> together.
    /// </summary>
    internal const int DefaultFiles = 10;

    /// <summary>The fewest and most files <see cref="FilesEnvVar"/> may ask for.</summary>
    internal const int MinFiles = 2;
    internal const int MaxFiles = 100;

    /// <summary>Changes how many files (current + backups) the log keeps; see <see cref="ParseFiles"/>.</summary>
    internal const string FilesEnvVar = "BEAGLE_SERVER_LOG_FILES";

    /// <summary>Files this process keeps (<see cref="FilesEnvVar"/>, else <see cref="DefaultFiles"/>).</summary>
    internal static readonly int Files = ParseFiles(Environment.GetEnvironmentVariable(FilesEnvVar));

    /// <summary>
    /// The file count <paramref name="raw"/> asks for: unset or unparseable is the default, and a
    /// number is clamped to <see cref="MinFiles"/>..<see cref="MaxFiles"/> — a bound is never lifted
    /// by a typo.
    /// </summary>
    internal static int ParseFiles(string? raw) =>
        int.TryParse(raw?.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
            ? Math.Clamp(n, MinFiles, MaxFiles)
            : DefaultFiles;

    /// <summary>Days a backup is kept after its last line by default, and the fewest and most <see cref="DaysEnvVar"/> may ask for.</summary>
    internal const int DefaultDays = 21;
    internal const int MinDays = 1;
    internal const int MaxDays = 365;

    /// <summary>Changes how many days a backup is kept; clamped like <see cref="FilesEnvVar"/>.</summary>
    internal const string DaysEnvVar = "BEAGLE_SERVER_LOG_DAYS";

    internal static readonly int Days = ParseDays(Environment.GetEnvironmentVariable(DaysEnvVar));

    internal static int ParseDays(string? raw) =>
        int.TryParse(raw?.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
            ? Math.Clamp(n, MinDays, MaxDays)
            : DefaultDays;

    /// <summary>
    /// A current file that began longer ago than this is rotated, however small it is. Six days, not seven: with the
    /// 21 days of a backup and a check every 6 hours, no line gets to be four weeks old.
    /// </summary>
    internal static readonly TimeSpan CurrentFileAge = TimeSpan.FromDays(6);

    /// <summary>How often a running daemon looks for files past their age.</summary>
    internal static readonly TimeSpan AgeCheckEvery = TimeSpan.FromHours(6);

    /// <summary>
    /// The most the log's files hold together in steady state: <paramref name="files"/> × <see cref="MaxBytes"/>.
    /// While rotation keeps failing the current file may grow to <see cref="HardCapBytes"/> before lines are dropped.
    /// </summary>
    internal static long BoundBytes(int files) => files * MaxBytes;

    /// <summary>The bound in words, for the start banner.</summary>
    internal static string BoundDescription(int files, int days) =>
        $"log bound: {files} files of up to {MaxBytes / (1024 * 1024)} MB ({BoundBytes(files) / (1024 * 1024)} MB; {FilesEnvVar} sets the count), older ones for {days} days ({DaysEnvVar})";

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

    /// <summary>Lines the queue holds before new ones are dropped (and counted).</summary>
    internal const int QueueCapacity = 8192;

    /// <summary>How long exit and a crash wait for queued lines to reach the disk.</summary>
    internal static readonly TimeSpan ExitFlushBound = TimeSpan.FromSeconds(2);

    private static readonly Channel<string> Queue = Channel.CreateBounded<string>(
        new BoundedChannelOptions(QueueCapacity)
        {
            // Wait, not DropWrite: in a Drop mode TryWrite reports success for the line it drops, so
            // a drop could not be counted. Nothing ever waits — only TryWrite is called, and with
            // Wait it returns false when the queue is full.
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });

    private static long _enqueued;
    private static long _dropped;
    private static long _processed; // guarded by FlushSignal
    private static readonly object FlushSignal = new();

    /// <summary>Test seam: the queue's counters, for a failure message.</summary>
    internal static string StateForTests => $"enqueued={Interlocked.Read(ref _enqueued)} processed={Interlocked.Read(ref _processed)} pendingDropped={Interlocked.Read(ref _dropped)}";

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
        Flush(TimeSpan.FromSeconds(30));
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

        // The startup rotation, first open and banner happen on the writer thread, before it
        // drains anything — so the banner still leads, and the first Log() of a daemon booting
        // on a stalled disk does not wait for it.
        new Thread(WriterLoop) { IsBackground = true, Name = "ServerLog writer" }.Start();

        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush(ExitFlushBound);
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Flush(ExitFlushBound);
    }

    private static void StartFile()
    {
        lock (Lock)
        {
            // The startup rotation and first open are deliberately outside the path-resolving try
            // in the constructor. They used to share it, so a failed File.Move — on Windows, a
            // tail, an editor or a second daemon holding a 5 MB server.log — nulled LogPath and
            // silenced the daemon for its whole life, worst of all exactly when someone was
            // tailing the log to debug it. A failed rotation is now what it is in steady state:
            // recorded in the backoff, retried later, and appended past in the meantime.
            _writer = OpenForStartup(LogPath!, Backoff, DateTime.UtcNow);
            _writer = KeepWithinAge(LogPath!, _writer, Backoff, DateTime.UtcNow, Files, Days);
            try
            {
                _writer?.Write(
                    $"=== session-server started {DateTime.UtcNow:O} pid={Environment.ProcessId} instance={BeagleTermPaths.InstanceName} {BoundDescription(Files, Days)} ==={Environment.NewLine}");
            }
            catch
            {
                try { _writer?.Dispose(); } catch { /* best effort */ }
                _writer = null; // the next batch reopens
            }
        }
    }

    /// <summary>
    /// The one thread that touches the file. A dedicated thread, not the pool: on a stalled disk
    /// it sits blocked in a write for as long as the disk takes, and a pool thread parked there is
    /// one fewer for the request handlers this exists to keep moving.
    /// </summary>
    private static void WriterLoop()
    {
        try { StartFile(); } catch { /* best effort: the first batch reopens */ }

        var reader = Queue.Reader;
        var batch = new StringBuilder();
        var sinceAgeCheck = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var more = reader.WaitToReadAsync().AsTask();
                // A daemon with nothing to log still lets its old files go.
                while (!more.IsCompleted || sinceAgeCheck.Elapsed >= AgeCheckEvery)
                {
                    var left = AgeCheckEvery - sinceAgeCheck.Elapsed;
                    if (left > TimeSpan.Zero && more.Wait(left)) break;
                    lock (Lock) _writer = KeepWithinAge(LogPath!, _writer, Backoff, DateTime.UtcNow, Files, Days);
                    sinceAgeCheck.Restart();
                }
                if (!more.GetAwaiter().GetResult()) return;
            }
            catch { return; }

            batch.Clear();
            var lines = 0;
            while (reader.TryRead(out var line))
            {
                batch.Append(line);
                lines++;
            }

            // Every drop happened while the queue was full, i.e. after the lines just drained.
            var dropped = Interlocked.Exchange(ref _dropped, 0);
            if (dropped > 0)
            {
                batch.Append(
                    $"[{DateTime.UtcNow:HH:mm:ss.fff}] [LogQueue] {dropped} line(s) dropped: the log could not keep up " +
                    $"(a slow or busy disk), and lines are dropped rather than holding the threads that log{Environment.NewLine}");
            }

            if (batch.Length > 0) WriteBatch(batch.ToString());

            lock (FlushSignal)
            {
                _processed += lines;
                Monitor.PulseAll(FlushSignal);
            }
        }
    }

    /// <summary>
    /// Waits until every line queued before the call has been written (or failed to be), up to
    /// <paramref name="timeout"/>. Returns false when the bound ran out first — a disk that is
    /// stuck must not hold shutdown or a crash report hostage. Never throws.
    /// </summary>
    internal static bool Flush(TimeSpan timeout)
    {
        if (LogPath is null) return true;
        var target = Interlocked.Read(ref _enqueued);
        var sw = Stopwatch.StartNew();
        lock (FlushSignal)
        {
            while (_processed < target)
            {
                var left = timeout - sw.Elapsed;
                if (left <= TimeSpan.Zero) return false;
                Monitor.Wait(FlushSignal, left);
            }
        }
        return true;
    }

    /// <summary>
    /// Rotates <paramref name="path"/> if it is oversized and opens it for appending. Neither
    /// step is allowed to fail the other: a rotation that cannot move the file (another process
    /// holds it) is recorded in <paramref name="backoff"/> and the oversized file is opened as
    /// is; an open that fails returns null so <see cref="Log"/> retries on its next line.
    /// </summary>
    internal static StreamWriter? OpenForStartup(string path, RotateBackoff backoff, DateTime now)
    {
        string? note = null;
        try
        {
            var length = File.Exists(path) ? new FileInfo(path).Length : 0;
            var rotation = RotateOversized(path);
            if (rotation.Rotated)
                note = RotationNote(Path.GetFileName(path), length, Files - 1, rotation.Removed, BoundBytes(Files));
            backoff.RecordSuccess();
        }
        catch
        {
            long position = 0;
            try { position = new FileInfo(path).Length; } catch { /* unknown size: retry on cooldown */ }
            backoff.RecordFailure(now, position);
        }

        try
        {
            var writer = Open(path);
            if (note is not null) writer.Write(note);
            return writer;
        }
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
    /// open handle on the file when they call this. One backup: for small side logs (the secrets
    /// backup hook's); the daemon's own log keeps <see cref="Files"/> through <see cref="RotateKeeping"/>.
    /// </summary>
    internal static bool RotateIfOversized(string path, long maxBytes) => RotateKeeping(path, maxBytes, backups: 1).Rotated;

    /// <summary>What a <see cref="RotateKeeping"/> did: whether it rotated, and the backups it removed (file names).</summary>
    internal readonly record struct Rotation(bool Rotated, IReadOnlyList<string> Removed);

    /// <summary>
    /// Once <paramref name="path"/> has reached <paramref name="maxBytes"/>: moves it aside to <c>path.0</c>, then
    /// makes it <c>path.1</c> (<see cref="ShiftBackups"/>). Aside FIRST, and that move throws when it fails (the
    /// caller's backoff owns retrying): it is the one another process refuses by holding the file, and with the
    /// backups shifted before it, every retry cost the oldest of them until none was left. A shift that fails after
    /// it leaves the file at <c>path.0</c>, and the next rotation finishes that before it moves anything else.
    /// Only <c>path.&lt;number&gt;</c> files are this log's history; nothing else in the directory is touched.
    /// </summary>
    internal static Rotation RotateKeeping(string path, long maxBytes, int backups)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < maxBytes) return new Rotation(false, []);
        backups = Math.Max(1, backups);

        var removed = new List<string>();
        if (File.Exists(path + ".0")) ShiftBackups(path, backups, removed);
        File.Move(path, path + ".0");
        try { ShiftBackups(path, backups, removed); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* finished by the next rotation */ }
        return new Rotation(true, removed);
    }

    /// <summary>
    /// Moves <c>path.0</c> to <c>path.1</c>, and each backup in its way up one number, oldest first, as far as the first
    /// free number. With none free the oldest makes room; what a larger bound left past <paramref name="backups"/> goes too.
    /// </summary>
    private static void ShiftBackups(string path, int backups, List<string> removed)
    {
        var numbered = Backups(path);
        var free = Enumerable.Range(1, backups).FirstOrDefault(n => !numbered.ContainsKey(n));
        foreach (var (n, file) in numbered)
        {
            if (n < backups || (n == backups && free != 0)) continue;
            File.Delete(file);
            removed.Add(Path.GetFileName(file));
        }
        for (var n = (free == 0 ? backups : free) - 1; n >= 0; n--)
            File.Move($"{path}.{n}", $"{path}.{n + 1}");
    }

    /// <summary>The numbered backups of <paramref name="path"/>, one still on its way (<c>.0</c>) included.</summary>
    private static SortedDictionary<int, string> Backups(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var name = Path.GetFileName(path);
        var numbered = new SortedDictionary<int, string>();
        // The search pattern is only a prefilter: .NET's "name.*" also matches "name" itself.
        foreach (var file in Directory.EnumerateFiles(dir, name + ".*"))
        {
            var fileName = Path.GetFileName(file);
            if (fileName.Length <= name.Length + 1 || !fileName.StartsWith(name + ".", StringComparison.Ordinal)) continue;
            var suffix = fileName[(name.Length + 1)..];
            if (int.TryParse(suffix, out var n) && n >= 0 && suffix == n.ToString(System.Globalization.CultureInfo.InvariantCulture))
                numbered[n] = file;
        }
        return numbered;
    }

    /// <summary>
    /// Removes the backups last written more than <paramref name="days"/> days before <paramref name="now"/> and
    /// returns their names. The current file is never one of them. One that another process holds stays for the next check.
    /// </summary>
    internal static IReadOnlyList<string> RemoveExpired(string path, int days, DateTime now)
    {
        var removed = new List<string>();
        foreach (var file in Backups(path).Values)
        {
            if (now - File.GetLastWriteTimeUtc(file) <= TimeSpan.FromDays(days)) continue;
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            removed.Add(Path.GetFileName(file));
        }
        return removed;
    }

    /// <summary>
    /// When the file began: the date in its first line, which is a start banner or a <c>[Rotate]</c> note. Not the file
    /// system's creation time: Windows gives a new file the one of the file just moved away from its name, and Linux may
    /// not have one. Null when the first line has no date (a file an older build rotated): <see cref="KeepWithinAge"/>
    /// ends that one at the first check that goes through.
    /// </summary>
    internal static DateTime? BeganAt(string path)
    {
        if (!File.Exists(path)) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var head = new byte[512];
        var line = Encoding.UTF8.GetString(head, 0, stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false)).Split('\n')[0];
        var date = System.Text.RegularExpressions.Regex.Match(line, @"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?Z");
        return date.Success && DateTime.TryParse(date.Value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var began)
            ? began
            : null;
    }

    /// <summary>
    /// The age bound, applied: rotates a current file that began too long ago, or that does not say when it began (at
    /// every check, not only at the start: a start that finds the file held would leave it there for good; the file after
    /// it has its date), removes the backups past their days, and writes down what it did. Returns the writer to go on with, always a newly opened one: another daemon of this
    /// instance may have moved the file since the last check. Best effort, on the writer thread; what fails is tried
    /// again at the next check.
    /// </summary>
    internal static StreamWriter? KeepWithinAge(string path, StreamWriter? writer, RotateBackoff backoff, DateTime now, int files, int days)
    {
        var notes = new StringBuilder();
        try
        {
            writer?.Dispose();
            using var alone = HoldFiles(path);
            var length = File.Exists(path) ? new FileInfo(path).Length : 0;
            if (length > 0 && (BeganAt(path) is not { } began || now - began > CurrentFileAge))
            {
                var rotation = RotateKeeping(path, maxBytes: 0, files - 1);
                backoff.RecordSuccess();
                notes.Append(RotationNote(Path.GetFileName(path), length, files - 1, rotation.Removed, BoundBytes(files)));
            }
            if (RemoveExpired(path, days, now) is { Count: > 0 } removed)
                notes.Append($"[{now:O}] [Rotate] removed {string.Join(", ", removed)}: last written more than {days} days ago ({DaysEnvVar} sets the days){Environment.NewLine}");
        }
        catch (Exception ex)
        {
            notes.Append($"[{now:O}] [Rotate] the check for old files could not finish ({ex.GetType().Name}); trying again later{Environment.NewLine}");
        }

        try
        {
            writer = Open(path);
            if (notes.Length > 0) WriteLine(writer, notes.ToString());
            return writer;
        }
        catch { return null; } // the next batch reopens
    }

    /// <summary>
    /// Held while files are moved or removed, so that two daemons of one instance cannot both act on what only one of
    /// them saw. Throws when the other has it; the caller tries again later. The empty lock file stays: removing it
    /// would let a third process lock a new one beside it.
    /// </summary>
    private static FileStream HoldFiles(string path) =>
        new(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    /// <summary>The size bound for the daemon's own log: <see cref="RotateKeeping"/> with the files held.</summary>
    private static Rotation RotateOversized(string path)
    {
        using var alone = HoldFiles(path);
        return RotateKeeping(path, MaxBytes, Files - 1);
    }

    /// <summary>
    /// The <c>[Rotate]</c> line a rotation leaves at the top of the fresh file. It carries the full date: that is what
    /// <see cref="BeganAt"/> reads.
    /// </summary>
    internal static string RotationNote(string fileName, long length, int backups, IReadOnlyList<string> removed, long boundBytes) =>
        $"[{DateTime.UtcNow:O}] [Rotate] {fileName} moved to {fileName}.1 at {length} bytes; " +
        $"keeping {backups} older file(s), {boundBytes / (1024 * 1024)} MB in all ({FilesEnvVar} sets the count)" +
        (removed.Count > 0 ? $"; removed {string.Join(", ", removed)}" : "") + Environment.NewLine;

    /// <summary>
    /// True when a line must be dropped rather than appended: the file is at
    /// <see cref="HardCapBytes"/> and the backoff says a rotation is not due, so writing would
    /// only grow a file nothing can rotate. With no failure on record the line is written and
    /// the normal rotation runs after it.
    /// </summary>
    internal static bool ExceedsHardCap(long length, RotateBackoff backoff, DateTime now)
        => length >= HardCapBytes && !backoff.ShouldAttempt(now, length);

    internal static StreamWriter Open(string path) => new(StreamFactory(path)) { AutoFlush = true };

    // Shared read so a user can tail the live log; shared write so a second process of the
    // same instance (a test host beside a dev daemon) can still open it rather than crash
    // its own logging.
    private static Stream OpenFile(string path) => new FileStream(path, FileMode.Append, FileAccess.Write,
        FileShare.ReadWrite | FileShare.Delete);

    private static Func<string, Stream> StreamFactory = OpenFile;

    /// <summary>
    /// Test seam: every write from now on goes to the stream <paramref name="factory"/> makes —
    /// a stream that blocks stands in for a disk another process saturates. Disposing restores the file.
    /// </summary>
    internal static IDisposable UseStreamForTests(Func<Stream> factory)
    {
        Swap(_ => factory());
        return new Restore();
    }

    private static void Swap(Func<string, Stream> factory)
    {
        lock (Lock)
        {
            try { _writer?.Dispose(); } catch { /* best effort */ }
            _writer = null;
            StreamFactory = factory;
        }
    }

    private sealed class Restore : IDisposable
    {
        public void Dispose() => Swap(OpenFile);
    }

    /// <summary>
    /// Appends one line (or a batch of them) and returns the file length afterwards.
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
        // Counted after the enqueue: the writer may briefly have processed a line Flush has not
        // counted yet, which only makes a concurrent Flush's target lower, never unreachable.
        if (Queue.Writer.TryWrite(line)) Interlocked.Increment(ref _enqueued);
        else Interlocked.Increment(ref _dropped);
    }

    /// <summary>
    /// Appends a batch of lines on the writer thread: the disk-space floor, the hard cap and the
    /// rotation, exactly as they applied per line before, now applied per batch.
    /// </summary>
    private static void WriteBatch(string text)
    {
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
                var position = WriteLine(_writer, text);
                if (position >= MaxBytes && Backoff.ShouldAttempt(DateTime.UtcNow, position))
                    Rotate(position);
            }
            catch
            {
                // Best effort. A failed write or rotation must not take the daemon down; the
                // next batch reopens the writer if it was lost. Dispose before dropping it, or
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
        Rotation rotation;
        try
        {
            rotation = RotateOversized(LogPath!);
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
        if (rotation.Rotated)
            _writer.Write(RotationNote(Path.GetFileName(LogPath!), position, Files - 1, rotation.Removed, BoundBytes(Files)));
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
