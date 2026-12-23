using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BeagleTerm.Utilities;

/// <summary>
/// The files of a log that is bounded in size, number and age: <c>x.log</c> and its backups <c>x.log.1</c> (the newest)
/// and up. The rules for the session server's <c>server.log</c> and the PTY host's <c>ptyhost.log</c>.
/// <para>One file without dependencies: the PTY host compiles it in rather than referencing this project.</para>
/// </summary>
internal static class LogFiles
{
    /// <summary>Rotate once the current file reaches this size.</summary>
    internal const long MaxBytes = 10L * 1024 * 1024;

    /// <summary>
    /// Files the log keeps by default, the current one included: <c>server.log</c> and
    /// <c>server.log.1</c> … <c>server.log.9</c>, at most <c>ServerLog.BoundBytes</c> together.
    /// </summary>
    internal const int DefaultFiles = 10;

    /// <summary>The fewest and most files <see cref="FilesEnvVar"/> may ask for.</summary>
    internal const int MinFiles = 2;
    internal const int MaxFiles = 100;

    /// <summary>Changes how many files (current + backups) the log keeps; see <see cref="ParseFiles"/>.</summary>
    internal const string FilesEnvVar = "BEAGLE_SERVER_LOG_FILES";

    /// <summary>
    /// The file count <paramref name="raw"/> asks for: unset or unparseable is the default, and a
    /// number is clamped to <see cref="MinFiles"/>..<see cref="MaxFiles"/> — a bound is never lifted
    /// by a typo.
    /// </summary>
    internal static int ParseFiles(string? raw) =>
        int.TryParse(raw?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? Math.Clamp(n, MinFiles, MaxFiles)
            : DefaultFiles;

    /// <summary>Days a backup is kept after its last line by default, and the fewest and most <see cref="DaysEnvVar"/> may ask for.</summary>
    internal const int DefaultDays = 21;
    internal const int MinDays = 1;
    internal const int MaxDays = 365;

    /// <summary>Changes how many days a backup is kept; clamped like <see cref="FilesEnvVar"/>.</summary>
    internal const string DaysEnvVar = "BEAGLE_SERVER_LOG_DAYS";

    internal static int ParseDays(string? raw) =>
        int.TryParse(raw?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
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
    /// Moves <paramref name="path"/> to <c>path.1</c> (replacing an existing backup) once it has
    /// reached <paramref name="maxBytes"/>. Returns whether a rotation happened. Callers hold no
    /// open handle on the file when they call this. One backup: for small side logs (the secrets
    /// backup hook's); the daemon's own log keeps several files through <see cref="RotateKeeping"/>.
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
            if (int.TryParse(suffix, out var n) && n >= 0 && suffix == n.ToString(CultureInfo.InvariantCulture))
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
    /// not have one. Null when the first line has no date (a file an older build rotated): that one is
    /// ended at the first check that goes through.
    /// </summary>
    internal static DateTime? BeganAt(string path)
    {
        if (!File.Exists(path)) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var head = new byte[512];
        var line = Encoding.UTF8.GetString(head, 0, stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false)).Split('\n')[0];
        var date = Regex.Match(line, @"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?Z");
        return date.Success && DateTime.TryParse(date.Value, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var began)
            ? began
            : null;
    }

    /// <summary>
    /// Held while files are moved or removed, so that two daemons of one instance cannot both act on what only one of
    /// them saw. Throws when the other has it; the caller tries again later. The empty lock file stays: removing it
    /// would let a third process lock a new one beside it.
    /// </summary>
    internal static FileStream HoldFiles(string path) =>
        new(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    /// <summary>
    /// Every bound at once, for a log that is opened per line and never held: ends a current file that is too large or
    /// began too long ago, and removes the backups past their days. Any process may ask, whether or not one that writes
    /// the log runs: a writer that finds no file starts a new one. Says what it did, or null when there was nothing to
    /// do. Throws when the files are held; the caller tries again later.
    /// </summary>
    internal static string? KeepWithinLimits(string path, int files, int days, DateTime now)
    {
        if (!Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(path)))) return null;
        using var alone = HoldFiles(path);
        var length = File.Exists(path) ? new FileInfo(path).Length : 0;
        var end = length >= MaxBytes || (length > 0 && (BeganAt(path) is not { } began || now - began > CurrentFileAge));
        var rotation = end ? RotateKeeping(path, maxBytes: 0, files - 1) : new Rotation(false, []);
        var name = Path.GetFileName(path);
        var said = new List<string>();
        if (rotation.Rotated) said.Add($"{name} moved to {name}.1 at {length} bytes");
        if (rotation.Removed.Count > 0) said.Add($"removed {string.Join(", ", rotation.Removed)}: more than {files} files");
        if (RemoveExpired(path, days, now) is { Count: > 0 } old) said.Add($"removed {string.Join(", ", old)}: last written more than {days} days ago");
        return said.Count == 0 ? null : string.Join("; ", said);
    }
}
