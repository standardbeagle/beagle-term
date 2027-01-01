using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Pages;

/// <summary>A page the shelf holds, by what is known of it without reading its text.</summary>
internal sealed record SavedPage(string Hash, int Bytes);

/// <summary>
/// The text of whole HTML pages in <c>posts.db</c> (table <c>pages</c>), once per distinct page by its SHA-256, and read when somebody
/// asks for it. Written in the transaction of what shows the page, and deleted once nothing does.
/// </summary>
/// <param name="open">Opens the file; null where there is none, and then the shelf is empty.</param>
internal sealed class PageShelf(Func<SqliteConnection>? open)
{
    internal const string CreateTable = "CREATE TABLE IF NOT EXISTS pages(hash TEXT PRIMARY KEY, body TEXT NOT NULL);";

    internal static void Write(SqliteConnection db, SqliteTransaction tx, string hash, string text)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO pages(hash, body) VALUES($h, $b)";
        cmd.Parameters.AddWithValue("$h", hash);
        cmd.Parameters.AddWithValue("$b", text);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Deletes the pages nothing shows any more.</summary>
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
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT body FROM pages WHERE hash = $h";
            cmd.Parameters.AddWithValue("$h", hash);
            return cmd.ExecuteScalar() as string;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"page shelf: a page was not read ({ex.GetType().Name})");
            return null;
        }
    }
}
