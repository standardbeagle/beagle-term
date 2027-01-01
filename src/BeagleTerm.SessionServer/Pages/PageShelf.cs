using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Pages;

/// <summary>A page the shelf holds, by what is known of it without reading its text.</summary>
internal sealed record SavedPage(string Hash, int Bytes);

/// <summary>
/// The text of whole HTML pages in <c>posts.db</c> (table <c>pages</c>), once per distinct page by its SHA-256, and read when somebody
/// asks for it. Written in the transaction of what shows the page, and deleted once nothing does.
/// <para>
/// A post shows its page by its row. What is not in the file itself, a surface, holds its page (<see cref="Hold"/>): table
/// <c>page_holds</c>, under a name of this daemon's own. Two daemons have the file open during a live upgrade, and an older build's
/// clean-up knows nothing of holds, so the file itself keeps a held page (trigger <c>held_pages_stay</c>). What a daemon that ended
/// held is let go once one has the file to itself (<see cref="LetGoOthers"/>). Model: <c>surface-page</c>.
/// </para>
/// </summary>
/// <param name="open">Opens the file; null where there is none, and then the shelf is empty.</param>
/// <param name="hasRoom">Whether the disk has room for another page; null: always.</param>
internal sealed class PageShelf(Func<SqliteConnection>? open, Func<bool>? hasRoom = null)
{
    /// <summary>A page up to this size stays in memory, with what shows it; a larger one goes on the shelf.</summary>
    internal const int MaxInMemory = 64 * 1024;

    internal const string CreateTable = """
        CREATE TABLE IF NOT EXISTS pages(hash TEXT PRIMARY KEY, body TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS page_holds(holder TEXT NOT NULL, hash TEXT NOT NULL, PRIMARY KEY(holder, hash));
        CREATE TRIGGER IF NOT EXISTS held_pages_stay BEFORE DELETE ON pages
          WHEN EXISTS (SELECT 1 FROM page_holds WHERE hash = OLD.hash) BEGIN SELECT RAISE(IGNORE); END;
        """;

    private readonly string _holder = Guid.NewGuid().ToString("N");
    /// <summary>How many hold each page here. Its lock is held over the file too, so a hold and the last letting go do not cross.</summary>
    private readonly Dictionary<string, int> _held = new(StringComparer.Ordinal);

    /// <summary>Puts a page here and reads it back; throws when that is not what was written, and then the caller rolls back.</summary>
    internal static void Write(SqliteConnection db, SqliteTransaction tx, string hash, string text)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO pages(hash, body) VALUES($h, $b) ON CONFLICT(hash) DO UPDATE SET body = excluded.body WHERE body <> excluded.body";
        cmd.Parameters.AddWithValue("$h", hash);
        cmd.Parameters.AddWithValue("$b", text);
        cmd.ExecuteNonQuery();
        if (Read(db, tx, hash) != text) throw new InvalidDataException("A page did not read back as it was written");
    }

    /// <summary>
    /// Keeps a page here until <see cref="LetGo"/>, once for each call. With its <paramref name="text"/> it is put here first, read back
    /// and compared before it counts as saved; false when that failed, and then the text is still the caller's to keep and nothing is
    /// held. Without, the page is expected here: one that is not stays missing, and is held all the same.
    /// </summary>
    internal bool Hold(string hash, string? text = null)
    {
        lock (_held)
        {
            var already = _held.GetValueOrDefault(hash);
            if (!(already > 0 && (text is null || Has(hash))) && !Put(hash, text) && text is not null) return false;
            _held[hash] = already + 1;
            return true;
        }
    }

    /// <summary>One holder less; with the last, the page goes unless a post shows it.</summary>
    internal void LetGo(string hash)
    {
        lock (_held)
        {
            if (!_held.TryGetValue(hash, out var holders)) return;
            if (holders > 1) { _held[hash] = holders - 1; return; }
            _held.Remove(hash);
            DeleteHolds("holder = $me AND hash = $h", hash);
        }
    }

    /// <summary>This daemon has the file to itself now: what others held, which have ended, is held no more.</summary>
    internal void LetGoOthers()
    {
        lock (_held) DeleteHolds("holder <> $me", null);
    }

    private bool Put(string hash, string? text)
    {
        if (open is null || (text is not null && hasRoom?.Invoke() == false)) return false;
        try
        {
            using var db = open();
            using var tx = db.BeginTransaction();
            if (text is not null) Write(db, tx, hash, text);
            using (var hold = db.CreateCommand())
            {
                hold.Transaction = tx;
                hold.CommandText = "INSERT OR IGNORE INTO page_holds(holder, hash) SELECT $me, hash FROM pages WHERE hash = $h";
                hold.Parameters.AddWithValue("$me", _holder);
                hold.Parameters.AddWithValue("$h", hash);
                hold.ExecuteNonQuery();
            }
            tx.Commit();
            return true;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"page shelf: a page was not saved ({ex.GetType().Name}){(text is null ? "" : "; it stays in memory")}");
            return false;
        }
    }

    /// <summary>Whether the page is here and held in the file too: one that came after <see cref="Hold"/> found none is not.</summary>
    private bool Has(string hash)
    {
        try
        {
            using var db = open!();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM pages JOIN page_holds USING(hash) WHERE hash = $h AND holder = $me";
            cmd.Parameters.AddWithValue("$me", _holder);
            cmd.Parameters.AddWithValue("$h", hash);
            return cmd.ExecuteScalar() is not null;
        }
        catch (Exception) { return false; } // the caller puts it here again, and says so when that fails
    }

    private void DeleteHolds(string which, string? hash)
    {
        if (open is null) return;
        try
        {
            using var db = open();
            using var tx = db.BeginTransaction();
            using (var cmd = db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM page_holds WHERE " + which;
                cmd.Parameters.AddWithValue("$me", _holder);
                if (hash is not null) cmd.Parameters.AddWithValue("$h", hash);
                cmd.ExecuteNonQuery();
            }
            DeleteUnshown(db, tx);
            tx.Commit();
        }
        catch (Exception ex)
        {
            ServerLog.Log($"page shelf: a page was not let go ({ex.GetType().Name}); the next daemon does it");
        }
    }

    /// <summary>Deletes the pages nothing shows any more; held ones stay, by the file's own rule.</summary>
    internal static void DeleteUnshown(SqliteConnection db, SqliteTransaction? tx = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM pages WHERE hash NOT IN (SELECT page_hash FROM posts WHERE page_hash IS NOT NULL)";
        cmd.ExecuteNonQuery();
    }

    /// <summary>Every page's size, by its hash. octet_length asks the row's header: no page is read.</summary>
    internal static Dictionary<string, SavedPage> Sizes(SqliteConnection db)
    {
        var pages = new Dictionary<string, SavedPage>(StringComparer.Ordinal);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT hash, octet_length(body) FROM pages";
        using var r = cmd.ExecuteReader();
        while (r.Read()) pages[r.GetString(0)] = new SavedPage(r.GetString(0), r.GetInt32(1));
        return pages;
    }

    /// <summary>
    /// A page's text, or null when it is not here. Never under a store's lock, for a large page takes a while: one statement reads one
    /// state of the file, so a page that is removed meanwhile comes whole or not at all.
    /// </summary>
    internal string? Read(string hash)
    {
        if (open is null) return null;
        try
        {
            using var db = open();
            return Read(db, null, hash);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"page shelf: a page was not read ({ex.GetType().Name})");
            return null;
        }
    }

    private static string? Read(SqliteConnection db, SqliteTransaction? tx, string hash)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT body FROM pages WHERE hash = $h";
        cmd.Parameters.AddWithValue("$h", hash);
        return cmd.ExecuteScalar() as string;
    }
}
