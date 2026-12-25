using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.Store;

/// <summary>A damaged or lost database was replaced: what the user has to be told.</summary>
/// <param name="DamagedFile">Where the damaged file is now; null when there was no file any more.</param>
/// <param name="CopyTakenAt">When the copy now in use was made; null when there was none and the store started new.</param>
public sealed record StoreRecovery(string? DamagedFile, DateTimeOffset? CopyTakenAt)
{
    internal string Marker { get; init; } = "";

    /// <summary>The user has been told. Until then every start reports it again, a crash in between included.</summary>
    public void Told()
    {
        try { if (Marker.Length > 0) File.Delete(Marker); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// Opens a database that a start depends on. A damaged file is moved aside under a dated name, never deleted, and the
/// newest good copy (<see cref="StoreCopies"/>) takes its place, or a new store. Every other failure is thrown as a
/// <see cref="StoreUnavailableException"/> and changes nothing: putting a healthy database aside is the worst outcome here.
/// A file that is gone or empty while copies of it are here is damage too (a power cut leaves one): SQLite would begin a new
/// database in its place without a word. The rule about copies is in tests/Statewalk/models/checked/desktops-file-copies.kdl.
///
/// <para>
/// Only one process may move it, and only while nobody uses it: the caller's <c>mayMove</c> (a session server must own its
/// socket) and then <see cref="StoreHold"/> alone. The move is several steps; a note beside the file
/// (<c>&lt;db&gt;.recovering</c>) lets the next start finish one that was cut off. Modelled in
/// tests/Statewalk/models/checked/desktops-file-owner.kdl.
/// </para>
/// </summary>
public static class SessionStoreOpener
{
    /// <param name="Gone">There was no file to put aside under that name.</param>
    private sealed record Note(string Damaged, string? Copy, bool Gone = false);

    /// <summary>The daily copy found damage: the next start reads every page, also of a file too large to read at each start.</summary>
    internal static string SuspectNoteOf(string path) => path + ".damage-found";

    /// <param name="what">What the file holds, as the user knows it ("saved desktops").</param>
    /// <param name="mayMove">
    /// Asked before anything is moved: what proves this process may, held until it is done, or null when it may not. Null for
    /// a file whose only users are found by <see cref="StoreHold"/>.
    /// </param>
    public static (SessionStore Store, StoreRecovery? Recovered) Open(string path, string what, Func<IDisposable?>? mayMove, Action<string> log)
    {
        path = Path.GetFullPath(path);
        // Twice: the first look may find a damaged file or a half-finished move, the second opens what replaced it.
        for (var last = false; ; last = true)
        {
            var failure = TryOpen(path, replaced: last, log, out var store);
            if (failure is null) return (store!, Untold(path));
            var cause = failure is UnfinishedMoveException ? StoreFaultCause.Damaged : StoreFault.CauseOf(failure, path);
            if (cause != StoreFaultCause.Damaged) throw new StoreUnavailableException(cause, path, what, failure);
            // What was put in place, or a file its own check calls sound, does not open either: nothing more to conclude.
            if (last) throw new StoreUnavailableException(StoreFaultCause.Other, path, what, failure);

            log($"{path} can't be used ({failure.GetType().Name}: {failure.Message}); looking for a copy");
            // Outside every catch: what it throws (another server has the socket) is the caller's.
            IDisposable? right = null;
            if (mayMove is not null && (right = mayMove()) is null)
                throw new StoreUnavailableException(StoreFaultCause.Damaged, path, what, failure);
            using (right)
            {
                try
                {
                    using var alone = StoreHold.Alone(path);
                    if (alone is not null) { Replace(path, log); continue; }
                }
                catch (Exception ex)
                {
                    log($"{path} was not put aside: {ex.GetType().Name}: {ex.Message}");
                    throw new StoreUnavailableException(StoreFault.CauseOf(ex, path), path, what, ex);
                }
                throw new StoreUnavailableException(StoreFaultCause.Damaged, path, what, failure);
            }
        }
    }

    private static Exception? TryOpen(string path, bool replaced, Action<string> log, out SessionStore? store)
    {
        store = null;
        try
        {
            // Held from here until the store holds it itself, so no move begins between the look at the note and the open.
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var hold = Hold(path);
            if (IsMoveUnfinished(path)) return new UnfinishedMoveException();
            // Copies prove there was a store. Once they have been tried and none was good, there is only a new one.
            var mayBeNew = replaced || StoreCopies.NewestFirst(path).Count == 0;
            if (!mayBeNew && StoreCheck.IsGone(path)) return new StoreDamagedException("the file is gone or empty, and there are copies of it");
            var suspect = File.Exists(SuspectNoteOf(path));
            store = SessionStore.OpenVerified(path, everyPage: suspect, mayBeNew, log);
            // It is sound, and nobody stages a copy while this store holds the file: what is left of an earlier repair goes.
            // A note written during this open (the copy before a schema change found damage) is for the next start.
            if (suspect) Drop(SuspectNoteOf(path));
            foreach (var left in new[] { StagedOf(path), StagedOf(path) + ".part", NoteOf(path) + ".tmp" }) Drop(left);
            return null;
        }
        catch (Exception ex) { return ex; }
    }

    /// <summary>
    /// The damaged file is away and what follows it is not done: its copy is not in place, or its WAL, which must never be
    /// read into another file, is still here. With neither, a new store is all that is missing.
    /// </summary>
    private static bool IsMoveUnfinished(string path) =>
        !File.Exists(path) && ReadNote(path) is { } note && File.Exists(note.Damaged)
        && (note.Copy is not null || File.Exists(path + "-wal") || File.Exists(path + "-shm"));

    /// <summary>Another process moving the file has it for a moment only; that is waited out like any lock.</summary>
    private static IDisposable? Hold(string path)
    {
        try { return StoreHold.Share(path); }
        catch (IOException ex) { throw new SqliteException($"{path} is being replaced: {ex.Message}", 5); }
    }

    private sealed class UnfinishedMoveException() : Exception("an earlier start was cut off while putting it aside");

    /// <summary>Held alone. Everything that can fail for want of room comes before the first file is moved.</summary>
    private static void Replace(string path, Action<string> log)
    {
        var staged = StagedOf(path);
        if (File.Exists(path))
        {
            // Another start may have put it right while this one waited for its turn.
            if (!IsDamaged(path)) return;
            File.Delete(staged);
            var copy = StageNewestGood(path, staged, log);
            WriteNote(path, new Note(FreeName(path), copy));
        }
        else if (ReadNote(path) is not { Copy: not null } || !File.Exists(staged))
        {
            // Cut off after the file was moved, or it was gone to begin with.
            var begun = ReadNote(path) ?? new Note(FreeName(path), null, Gone: true);
            File.Delete(staged);
            WriteNote(path, begun with { Copy = StageNewestGood(path, staged, log) });
        }
        var note = ReadNote(path) ?? throw new IOException("the note about the damaged file can't be read");
        // The file first: without it, its WAL can never be read into the one that takes its place while the note is there.
        if (File.Exists(path)) File.Move(path, note.Damaged);
        foreach (var side in new[] { "-wal", "-shm" })
            if (File.Exists(path + side)) File.Move(path + side, File.Exists(note.Damaged + side) ? FreeName(path) + side : note.Damaged + side);
        if (note.Copy is not null) File.Move(staged, path);
        log($"{path} was {(note.Gone ? "gone" : $"damaged and is now {note.Damaged}")}; in its place: {note.Copy ?? "a new one"}");
    }

    private static bool IsDamaged(string path)
    {
        if (StoreCheck.IsGone(path)) return true;
        try { StoreCheck.RunOn(path, readOnly: false); return false; }
        catch (Exception ex) when (StoreFault.IsDamage(ex)) { return true; }
    }

    /// <summary>Under its own name only once it is whole and checked: a start cut off here leaves nothing the next one would use.</summary>
    /// <exception cref="SessionStoreSchemaTooNewException">
    /// The newest copy that can be read is a newer build's. As for a file it wrote itself, the user updates, and that build
    /// goes back to it: going behind it to an older copy, or to none, would lose what it holds.
    /// </exception>
    private static string? StageNewestGood(string path, string staged, Action<string> log)
    {
        var part = staged + ".part";
        try
        {
            foreach (var copy in StoreCopies.NewestFirst(path))
            {
                File.Copy(copy, part, overwrite: true);
                using (var f = new FileStream(part, FileMode.Open, FileAccess.ReadWrite)) f.Flush(flushToDisk: true);
                try { StoreCheck.RunOn(part, readOnly: true); }
                catch (Exception ex) when (StoreFault.IsDamage(ex))
                {
                    log($"the copy {copy} is no use: {ex.Message}");
                    continue;
                }
                catch (SessionStoreSchemaTooNewException ex) { throw new SessionStoreSchemaTooNewException(ex, copy); }
                File.Move(part, staged, overwrite: true);
                return copy;
            }
            return null;
        }
        // A copy in WAL mode gets both when it is read.
        finally { foreach (var side in new[] { "", "-wal", "-shm" }) File.Delete(part + side); }
    }

    /// <summary>Named by the user's own clock: it is a file they are told to look for.</summary>
    private static string FreeName(string path)
    {
        var name = $"{path}.damaged-{DateTime.Now.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture)}";
        for (var n = 1; ; n++)
        {
            var candidate = n == 1 ? name : $"{name}-{n}";
            if (!File.Exists(candidate) && !File.Exists(candidate + "-wal") && !File.Exists(candidate + "-shm")) return candidate;
        }
    }

    private static string NoteOf(string path) => path + ".recovering";
    private static string StagedOf(string path) => path + ".restoring";

    private static void Drop(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void WriteNote(string path, Note note)
    {
        var temp = NoteOf(path) + ".tmp";
        using (var f = new FileStream(temp, FileMode.Create, FileAccess.Write))
        {
            JsonSerializer.Serialize(f, note);
            f.Flush(flushToDisk: true);
        }
        File.Move(temp, NoteOf(path), overwrite: true);
    }

    private static Note? ReadNote(string path)
    {
        try { return JsonSerializer.Deserialize<Note>(File.ReadAllBytes(NoteOf(path))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>The replacement a note still speaks of. A note whose file was never moved is left from a start cut off before it: dropped.</summary>
    private static StoreRecovery? Untold(string path)
    {
        if (ReadNote(path) is not { } note) return null;
        var recovery = new StoreRecovery(note.Gone ? null : note.Damaged, note.Copy is null ? null : StoreCopies.TakenAt(note.Copy)) { Marker = NoteOf(path) };
        if (note.Gone || File.Exists(note.Damaged)) return recovery;
        recovery.Told();
        return null;
    }
}
