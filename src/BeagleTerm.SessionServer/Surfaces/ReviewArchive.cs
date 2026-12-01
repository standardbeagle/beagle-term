using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using BeagleTerm.Capabilities;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Surfaces;

/// <summary>
/// One review the user closed: what was asked (the surface as it stood), and what became of it.
/// <para><see cref="Outcome"/> is one of:</para>
/// <list type="bullet">
/// <item><c>submitted</c> — the user answered (pressed an event action, sent a form, an interview round);</item>
/// <item><c>dismissed</c> — the user closed it without answering;</item>
/// <item><c>withdrawn</c> — the emitter took it down, or its terminal exited, while it still waited.</item>
/// </list>
/// </summary>
internal sealed record ReviewEntry(
    string ArchiveId,
    string SurfaceId,
    string OwnerProcessId,
    string EmitterName,
    string? PaneId,
    string Kind,
    string? Title,
    string Outcome,
    string? ActionId,
    string? ActionLabel,
    JsonElement? Values,
    JsonElement Data,
    string? Cwd,
    RepoIdentity? Repo,
    DateTime AskedAt,
    DateTime ClosedAt)
{
    /// <summary>What the entry costs the archive's byte bound: its question and its answer, in UTF-8.</summary>
    public int Bytes { get; init; }

    /// <summary>False when it could not be written to disk: it is held in memory until the daemon exits.</summary>
    public bool Saved { get; init; } = true;
}

/// <summary>
/// The daemon's archive of closed review panels (docs/features/surfaces.md, "Reviews"): every surface
/// the user was asked to review — one its emitter WAITED on, which is the daemon's own proof it asks
/// — goes here when the user submits it, dismisses it, or its emitter withdraws it. Nothing is deleted
/// on submit; the live surface simply stops being something to review.
///
/// <para>
/// Persisted in <c>reviews.db</c> in the daemon's data directory (SQLite, WAL, one connection per
/// operation, unpooled), so it survives a GUI reload and a daemon restart; the host that ran the
/// review keeps it, as with transcripts. A frame's page (<c>data.html</c>) is stored once per distinct
/// page by its hash: every interview round is the same page, and storing it per round would make the
/// page, not the answers, what fills the archive.
/// </para>
/// <para>
/// Bounds. The archive is a record of answers that the user may want to read back, but it grows by
/// one entry per answered question for as long as the daemon is used, so it is held to
/// <see cref="MaxEntries"/> entries and <see cref="MaxBytes"/> bytes. Over either, the OLDEST closed
/// entries go first — never the one being added — and every removal is logged with its ids and
/// announced (<see cref="Evicted"/> → <c>surface.archiveRemoved {reason:"over-cap"}</c>), so nothing
/// leaves without a trace. Nothing is ever removed by AGE: an old answer is no less worth reading
/// than a new one, and only the count and size bounds are reasons to let one go.
/// </para>
/// <para>
/// Failure. A write that fails (disk error, the free-space floor of <see cref="DiskSpaceGuard"/>) keeps
/// the entry in memory, marked <see cref="ReviewEntry.Saved"/> = false, and logs why: the answer has
/// already reached the agent, and the archive must never refuse or lose the user's record of it
/// silently. A database that cannot be opened is left untouched on disk (never deleted or replaced)
/// and the archive runs in memory for this daemon's life.
/// </para>
/// </summary>
internal sealed class ReviewArchive
{
    internal const int MaxEntries = 1000;
    internal const long MaxBytes = 64L * 1024 * 1024;
    private const int SchemaVersion = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _lock = new();
    private readonly string? _path;
    private readonly DiskSpaceGuard? _disk;
    private readonly int _maxEntries;
    private readonly long _maxBytes;
    /// <summary>Every entry, oldest first, without its page (<c>data.html</c>).</summary>
    private readonly List<ReviewEntry> _entries = [];
    /// <summary>Pages by hash, for entries held only in memory (memory mode, or a failed write).</summary>
    private readonly Dictionary<string, string> _pages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _pageOf = new(StringComparer.Ordinal);
    private bool _persistent;

    /// <summary>Raised (outside the lock) with the ids of entries removed to stay within the bounds.</summary>
    internal Action<IReadOnlyList<string>, string>? Evicted { get; set; }

    /// <param name="path">The database file; null keeps the archive in memory only (tests, a host with no data directory).</param>
    public ReviewArchive(string? path, DiskSpaceGuard? disk = null, int maxEntries = MaxEntries, long maxBytes = MaxBytes)
    {
        _path = path;
        _disk = disk;
        _maxEntries = Math.Max(1, maxEntries);
        _maxBytes = Math.Max(64 * 1024, maxBytes);
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var db = Open();
            Exec(db, "PRAGMA journal_mode = WAL");
            Exec(db, "PRAGMA synchronous = NORMAL");
            using (var v = db.CreateCommand())
            {
                v.CommandText = "PRAGMA user_version";
                var version = Convert.ToInt32(v.ExecuteScalar());
                if (version > SchemaVersion)
                    throw new InvalidOperationException($"reviews.db is schema {version}; this daemon reads {SchemaVersion}");
            }
            Exec(db, """
                CREATE TABLE IF NOT EXISTS reviews(
                  seq INTEGER PRIMARY KEY AUTOINCREMENT,
                  archive_id TEXT NOT NULL UNIQUE,
                  entry_json TEXT NOT NULL,
                  page_hash TEXT,
                  bytes INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS pages(
                  hash TEXT PRIMARY KEY,
                  body TEXT NOT NULL);
                """);
            Exec(db, $"PRAGMA user_version = {SchemaVersion}");
            using var read = db.CreateCommand();
            read.CommandText = "SELECT entry_json, page_hash, bytes FROM reviews ORDER BY seq";
            using var r = read.ExecuteReader();
            while (r.Read())
            {
                var entry = Parse(r.GetString(0));
                if (entry is null) continue;
                _entries.Add(entry with { Bytes = r.GetInt32(2) });
                if (!r.IsDBNull(1)) _pageOf[entry.ArchiveId] = r.GetString(1);
            }
            using (var sizes = db.CreateCommand())
            {
                sizes.CommandText = "SELECT hash, length(CAST(body AS BLOB)) FROM pages";
                using var sr = sizes.ExecuteReader();
                while (sr.Read()) _pageBytes[sr.GetString(0)] = sr.GetInt64(1);
            }
            _persistent = true;
        }
        catch (Exception ex)
        {
            _entries.Clear();
            _pageOf.Clear();
            _pageBytes.Clear();
            ServerLog.Log($"review archive: {path} could not be opened ({ex.GetType().Name}: {ex.Message}); " +
                "keeping reviews in memory for this daemon's life, the file is left as it is");
        }
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false,
        }.ToString());
        db.Open();
        Exec(db, "PRAGMA busy_timeout = 5000");
        return db;
    }

    private static void Exec(SqliteConnection db, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Whether entries reach disk (false: the database could not be opened, or no path).</summary>
    public bool IsPersistent { get { lock (_lock) return _persistent; } }

    public int Count { get { lock (_lock) return _entries.Count; } }

    /// <summary>Every entry, newest first, without its page.</summary>
    public IReadOnlyList<ReviewEntry> List(int limit = MaxEntries)
    {
        lock (_lock) return _entries.AsEnumerable().Reverse().Take(Math.Clamp(limit, 1, MaxEntries)).ToList();
    }

    /// <summary>One entry with its page put back into <c>data.html</c>; null when there is none.</summary>
    public ReviewEntry? Get(string archiveId)
    {
        ReviewEntry? entry;
        string? hash;
        lock (_lock)
        {
            entry = _entries.FirstOrDefault(e => e.ArchiveId == archiveId);
            if (entry is null) return null;
            _pageOf.TryGetValue(archiveId, out hash);
            if (hash is null) return entry;
            if (_pages.TryGetValue(hash, out var held)) return WithPage(entry, held);
        }
        if (!IsPersistent) return entry;
        try
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT body FROM pages WHERE hash = $h";
            cmd.Parameters.AddWithValue("$h", hash);
            return cmd.ExecuteScalar() is string body ? WithPage(entry, body) : entry;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"review archive: reading the page of {archiveId} failed ({ex.GetType().Name}); returning it without");
            return entry;
        }
    }

    private static ReviewEntry WithPage(ReviewEntry entry, string html)
    {
        if (JsonNode.Parse(entry.Data.GetRawText()) is not JsonObject data) return entry;
        data["html"] = html;
        return entry with { Data = JsonSerializer.SerializeToElement(data) };
    }

    /// <summary>
    /// Archives <paramref name="entry"/> and returns it as stored (its page taken out, its size and
    /// whether it reached disk filled in). Older entries over the bounds are removed and announced.
    /// </summary>
    public ReviewEntry Add(ReviewEntry entry)
    {
        var (data, page) = SplitPage(entry.Data);
        var hash = page is null ? null : Hash(page);
        var bytes = Encoding.UTF8.GetByteCount(data.GetRawText())
            + (entry.Values is { } v ? Encoding.UTF8.GetByteCount(v.GetRawText()) : 0)
            + Encoding.UTF8.GetByteCount(entry.Title ?? "") + 256;
        var stored = entry with { Data = data, Bytes = bytes };
        List<ReviewEntry> evicted;
        lock (_lock)
        {
            _entries.Add(stored);
            if (hash is not null) _pageOf[stored.ArchiveId] = hash;
            evicted = OverBoundsLocked(stored, page, hash);
            foreach (var e in evicted)
            {
                _entries.Remove(e);
                _pageOf.Remove(e.ArchiveId);
            }
            var saved = _persistent && Write(stored, page, hash, evicted);
            if (!saved)
            {
                stored = stored with { Saved = false };
                _entries[^1] = stored;
                if (page is not null) _pages[hash!] = page;
            }
            DropUnusedPagesLocked();
        }
        if (evicted.Count > 0)
        {
            ServerLog.Log($"review archive: removed {evicted.Count} oldest review(s) to stay within {_maxEntries} entries / " +
                $"{_maxBytes / (1024 * 1024)} MB: {string.Join(", ", evicted.Select(e => e.ArchiveId))}");
            Evicted?.Invoke(evicted.Select(e => e.ArchiveId).ToList(), "over-cap");
        }
        return stored;
    }

    /// <summary>The oldest entries (never <paramref name="adding"/>) to remove so the archive fits.</summary>
    private List<ReviewEntry> OverBoundsLocked(ReviewEntry adding, string? page, string? hash)
    {
        if (hash is not null && page is not null) _pageBytes.TryAdd(hash, Encoding.UTF8.GetByteCount(page));
        var gone = new HashSet<ReviewEntry>(ReferenceEqualityComparer.Instance);
        var evicted = new List<ReviewEntry>();
        foreach (var e in _entries)
        {
            if (_entries.Count - gone.Count <= _maxEntries && TotalLocked(gone) <= _maxBytes) break;
            if (ReferenceEquals(e, adding)) continue;
            gone.Add(e);
            evicted.Add(e);
        }
        return evicted;
    }

    /// <summary>Bytes held without <paramref name="without"/>: each entry, and each page in use once.</summary>
    private long TotalLocked(HashSet<ReviewEntry> without)
    {
        long total = 0;
        var pages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in _entries)
        {
            if (without.Contains(e)) continue;
            total += e.Bytes;
            if (_pageOf.TryGetValue(e.ArchiveId, out var h)) pages.Add(h);
        }
        foreach (var h in pages) total += _pageBytes.GetValueOrDefault(h);
        return total;
    }

    /// <summary>Each page's size in UTF-8 bytes, by hash.</summary>
    private readonly Dictionary<string, long> _pageBytes = new(StringComparer.Ordinal);

    /// <summary>Test seam: the bytes the archive counts against <see cref="MaxBytes"/>.</summary>
    internal long TotalBytes { get { lock (_lock) return TotalLocked(new HashSet<ReviewEntry>(ReferenceEqualityComparer.Instance)); } }

    private void DropUnusedPagesLocked()
    {
        var used = _pageOf.Values.ToHashSet(StringComparer.Ordinal);
        foreach (var h in _pages.Keys.Where(h => !used.Contains(h)).ToList()) _pages.Remove(h);
        foreach (var h in _pageBytes.Keys.Where(h => !used.Contains(h)).ToList()) _pageBytes.Remove(h);
    }

    private bool Write(ReviewEntry stored, string? page, string? hash, List<ReviewEntry> evicted)
    {
        if (_disk is not null && !_disk.HasRoom(out var transition))
        {
            if (transition is not null) ServerLog.Log($"review archive: {transition}");
            ServerLog.Log($"review archive: {stored.ArchiveId} kept in memory only: the disk is below its free-space floor");
            return false;
        }
        try
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            if (page is not null)
            {
                using var p = db.CreateCommand();
                p.Transaction = tx;
                p.CommandText = "INSERT OR IGNORE INTO pages(hash, body) VALUES($h, $b)";
                p.Parameters.AddWithValue("$h", hash);
                p.Parameters.AddWithValue("$b", page);
                p.ExecuteNonQuery();
            }
            using (var ins = db.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO reviews(archive_id, entry_json, page_hash, bytes) VALUES($id, $j, $h, $n)";
                ins.Parameters.AddWithValue("$id", stored.ArchiveId);
                ins.Parameters.AddWithValue("$j", Serialize(stored));
                ins.Parameters.AddWithValue("$h", (object?)hash ?? DBNull.Value);
                ins.Parameters.AddWithValue("$n", stored.Bytes);
                ins.ExecuteNonQuery();
            }
            foreach (var e in evicted)
            {
                using var del = db.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM reviews WHERE archive_id = $id";
                del.Parameters.AddWithValue("$id", e.ArchiveId);
                del.ExecuteNonQuery();
            }
            if (evicted.Count > 0)
                Exec(db, "DELETE FROM pages WHERE hash NOT IN (SELECT page_hash FROM reviews WHERE page_hash IS NOT NULL)", tx);
            tx.Commit();
            return true;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"review archive: writing {stored.ArchiveId} failed ({ex.GetType().Name}: {ex.Message}); kept in memory only");
            return false;
        }
    }

    internal static (JsonElement Data, string? Page) SplitPage(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("html", out var h) || h.ValueKind != JsonValueKind.String)
            return (data.Clone(), null);
        var obj = JsonNode.Parse(data.GetRawText())!.AsObject();
        obj.Remove("html");
        return (JsonSerializer.SerializeToElement(obj), h.GetString());
    }

    private static string Hash(string page) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(page))).ToLowerInvariant();

    internal static string Serialize(ReviewEntry e) => JsonSerializer.Serialize(e, Json);

    private static ReviewEntry? Parse(string json)
    {
        try { return JsonSerializer.Deserialize<ReviewEntry>(json, Json); }
        catch (JsonException ex)
        {
            ServerLog.Log($"review archive: skipped an unreadable row ({ex.Message})");
            return null;
        }
    }

    /// <summary>A fresh archive id.</summary>
    internal static string NewId() => "rv-" + Guid.NewGuid().ToString("N")[..16];
}
