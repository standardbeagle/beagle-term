using System.Globalization;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.Store;

/// <summary>
/// Copies of a database for the day it is damaged: one a day and one before its schema changes, the newest three kept, each checked before it counts. Made
/// with SQLite's own backup, so what is still in the WAL is in them. A copy that fails never pushes a good one out, and nor does
/// a copy of another store: one that was started new in the place of a lost one, by whichever build, must not age out the
/// copies of what was lost.
/// </summary>
public static class StoreCopies
{
    internal const int Kept = 3;
    internal static readonly TimeSpan Every = TimeSpan.FromHours(24);
    private const string Stamp = "yyyyMMdd'T'HHmmss'Z'";

    public enum Outcome { NotDue, Copied, NoRoom, SourceDamaged, Failed }

    /// <param name="free">Replaces the disk's answer (tests pretend it is full).</param>
    public static Outcome TakeIfDue(string path, DateTimeOffset now, Action<string> log, Func<long>? free = null)
    {
        path = Path.GetFullPath(path);
        // A copy from the future (the clock was wrong) counts for nothing.
        if (NewestFirst(path, now).Select(TakenAt).Any(t => t <= now && now - t < Every)) return Outcome.NotDue;
        return Take(path, now, log, free);
    }

    /// <summary>A copy now, whatever the day's says: before something changes the database for good (its schema).</summary>
    internal static Outcome Take(string path, DateTimeOffset now, Action<string> log, Func<long>? free = null)
    {
        path = Path.GetFullPath(path);
        var temp = $"{path}.copying-{Environment.ProcessId}";
        try
        {
            DropLeftovers(path, now);
            var need = Length(path) + Length(path + "-wal");
            if (!new DiskRoom(path, free).HasRoomFor(need, out var room))
            {
                log($"no copy of {path} now: it needs {DiskRoom.Describe(need, room)}");
                return Outcome.NoRoom;
            }
            using (var from = StoreCheck.Connect(path, SqliteOpenMode.ReadWrite))
            using (var to = StoreCheck.Connect(temp, SqliteOpenMode.ReadWriteCreate))
            {
                StoreCheck.KeepWalOnClose(from, true);
                from.BackupDatabase(to);
                using var one = to.CreateCommand();
                one.CommandText = "PRAGMA journal_mode = DELETE"; // one file, nothing beside it
                one.ExecuteNonQuery();
                StoreCheck.Run(to);
            }
            using (var f = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite)) f.Flush(flushToDisk: true);
            File.Move(temp, $"{path}.copy-{now.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)}", overwrite: true);
            Rotate(path, now, log);
            return Outcome.Copied;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or StoreDamagedException or SessionStoreSchemaTooNewException)
        {
            log($"no copy of {path} was made: {ex.GetType().Name}: {ex.Message}");
            if (!StoreFault.IsDamage(ex) || !SourceIsDamaged(path)) return Outcome.Failed;
            try { File.WriteAllText(SessionStoreOpener.SuspectNoteOf(path), ""); }
            catch (Exception no) when (no is IOException or UnauthorizedAccessException) { log($"the next start is not told of the damage in {path}: {no.Message}"); }
            return Outcome.SourceDamaged;
        }
        finally { Drop(temp); Drop(temp + "-journal"); Drop(temp + "-wal"); Drop(temp + "-shm"); }
    }

    /// <summary>
    /// The newest three of the store in use, and apart from them the newest three of any other: another store's, or a newer
    /// build's. A damaged copy counts for the store in use; one that cannot be read now is left for another day.
    /// </summary>
    private static void Rotate(string path, DateTimeOffset now, Action<string> log)
    {
        string? mine = null;
        int own = 0, others = 0;
        foreach (var copy in NewestFirst(path, now))
        {
            string? born;
            try { born = StoreCheck.BornAt(copy); }
            catch (Exception ex) when (StoreFault.IsDamage(ex)) { born = mine; }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException) { continue; }
            mine ??= born; // the first is the one just made
            if ((born == mine ? ++own : ++others) <= Kept) continue;
            File.Delete(copy);
            log($"{copy} is no longer kept");
        }
    }

    /// <summary>One dated in the future was made while the clock was wrong: it stays usable, behind every other.</summary>
    internal static IReadOnlyList<string> NewestFirst(string path, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        return [.. Beside(path, ".copy-").Where(f => TakenAt(f) is not null).OrderBy(f => TakenAt(f) > at).ThenByDescending(TakenAt)];
    }

    /// <summary>When a copy was made, from its name; null for a file that is not one.</summary>
    internal static DateTimeOffset? TakenAt(string copy)
    {
        var at = copy.LastIndexOf(".copy-", StringComparison.Ordinal);
        return at >= 0 && DateTimeOffset.TryParseExact(copy[(at + 6)..], Stamp, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var taken) ? taken : null;
    }

    /// <summary>The copy could be the broken one (its disk, its write): the user is told only of what they use.</summary>
    private static bool SourceIsDamaged(string path)
    {
        try { StoreCheck.RunOn(path, readOnly: false); return false; }
        catch (Exception ex) { return StoreFault.IsDamage(ex); }
    }

    /// <summary>What a process killed while copying left. Another one may be copying now, so only old ones.</summary>
    private static void DropLeftovers(string path, DateTimeOffset now)
    {
        foreach (var f in Beside(path, ".copying-"))
            if (now.UtcDateTime - File.GetLastWriteTimeUtc(f) > Every) Drop(f);
    }

    private static IEnumerable<string> Beside(string path, string kind)
    {
        var folder = Path.GetDirectoryName(path)!;
        return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, Path.GetFileName(path) + kind + "*") : [];
    }

    private static long Length(string file) => new FileInfo(file) is { Exists: true } f ? f.Length : 0;

    private static void Drop(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Asks for the daily copy while a store is open: soon after the start, then every hour, so a computer that sleeps still gets one.</summary>
public sealed class StoreCopyTimer : IDisposable
{
    internal static readonly TimeSpan First = TimeSpan.FromMinutes(2), Again = TimeSpan.FromHours(1);
    private readonly ITimer _timer;
    private int _busy;

    /// <param name="damaged">The live file failed its check: called once.</param>
    public StoreCopyTimer(string path, Action<string> log, Action damaged, TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        var told = false;
        StoreCopies.Outcome? said = null;
        _timer = time.CreateTimer(CallbackGuard.ForTimer("daily database copy", log, () =>
        {
            if (Interlocked.Exchange(ref _busy, 1) != 0) return;
            try
            {
                // The same reason every hour is one log line, not twenty-four.
                var lines = new List<string>();
                var outcome = StoreCopies.TakeIfDue(path, time.GetUtcNow(), lines.Add);
                if (outcome != said) lines.ForEach(log);
                said = outcome;
                if (outcome == StoreCopies.Outcome.SourceDamaged && !told) { told = true; damaged(); }
            }
            finally { Volatile.Write(ref _busy, 0); }
        }, time), null, First, Again);
    }

    public void Dispose() => _timer.Dispose();
}
