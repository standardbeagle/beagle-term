using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Projects;

/// <summary>A button on a notice. <see cref="Effect"/>: <c>event</c>, <c>open-panel:&lt;id&gt;</c>, <c>open-file:&lt;path&gt;[:&lt;line&gt;]</c>, <c>command:&lt;line&gt;</c>.</summary>
internal sealed record NoticeAction(string Id, string Label, string Effect);

/// <summary>Who posted a notice: the terminal its token proved, by name, and the agent running in it.</summary>
internal sealed record NoticeFrom(string? ProcessId, string? Name, string? Agent);

/// <summary>The user pressed one of a notice's actions.</summary>
internal sealed record NoticePressed(string ActionId, DateTime At);

/// <summary>
/// What a notice asked for no longer applies, and why (<see cref="InboxRule"/> decides):
/// <c>pressed</c> (the user pressed one of its actions), <c>answered</c> (the user typed into, or answered
/// a question of, the terminal that posted it, after it was posted), <c>poster-gone</c> (its terminal
/// ended and every action it offered went to that terminal). Distinct from <see cref="Notice.ReadAt"/>:
/// read is "seen", resolved is "handled". A resolved notice is also read.
/// </summary>
internal sealed record NoticeResolved(string Reason, DateTime At);

/// <summary>
/// One notice in a project's queue (<see cref="NoticeStore"/>). <see cref="Kind"/> is what it asks of
/// the user — <c>update</c> (status), <c>answer</c> (a direct reply), <c>action</c> (do something:
/// raises attention like needs-input). <see cref="Category"/> (<c>&lt;tool&gt;.&lt;kind&gt;</c>) and
/// <see cref="Severity"/> describe it for routing; <see cref="Routing"/> is reserved for a per-category
/// route (OS notification, toast, dock badge, silent) that configuration will decide — carried, not
/// acted on yet. <see cref="Key"/> de-duplicates: a post with the same project and key replaces it.
/// <see cref="Summary"/> is the poster's TL;DR (one or two sentences) that narrow places — the rail,
/// the inbox — show instead of the body; they fall back to the title.
/// </summary>
internal sealed record Notice(
    string Id,
    string ProjectKey,
    string ProjectName,
    string Kind,
    string Severity,
    string? Category,
    string? Key,
    string? Title,
    string? Body,
    string? Html,
    IReadOnlyList<NoticeAction> Actions,
    NoticeFrom From,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? ReadAt,
    NoticePressed? Pressed,
    string? Routing = null,
    string? Summary = null,
    NoticeResolved? Resolved = null)
{
    /// <summary>What it costs the store's byte bound.</summary>
    [JsonIgnore]
    public int Bytes => Encoding.UTF8.GetByteCount(Body ?? "") + Encoding.UTF8.GetByteCount(Html ?? "")
        + Encoding.UTF8.GetByteCount(Title ?? "") + Encoding.UTF8.GetByteCount(Summary ?? "") + 256;
}

/// <summary>
/// Each project's notice queue on this host: what agents and programs posted for the user — status
/// updates, direct answers, "your action needed" — kept until the user reads and dismisses them,
/// across reloads and daemon restarts. A notice lives on the host whose terminal posted it, keyed by
/// that host's project key (<see cref="ProjectRegistry"/>); the window merges hosts.
///
/// <para>
/// Bounds: <see cref="MaxPerProject"/> per project, <see cref="MaxNotices"/> and <see cref="MaxBytes"/>
/// in all. Over a bound the oldest READ notice goes first, then the oldest unread — never the one being
/// added — each logged and announced (<see cref="Removed"/> with <c>over-cap</c>). Nothing leaves by age.
/// Dismissing deletes. Persisted in <c>notices.db</c> beside <c>projects.db</c> (SQLite, WAL, unpooled);
/// a database that cannot be opened is left alone and the store runs in memory.
/// </para>
/// </summary>
internal sealed class NoticeStore
{
    internal const int MaxPerProject = 200;
    internal const int MaxNotices = 2000;
    internal const long MaxBytes = 128L * 1024 * 1024;
    private const int SchemaVersion = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _lock = new();
    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly int _maxPerProject;
    private readonly int _maxNotices;
    private readonly long _maxBytes;
    /// <summary>Oldest first.</summary>
    private readonly List<Notice> _notices = [];
    private bool _persistent;
    /// <summary>Where an HTML notice's page is written for the viewer to open; null in memory mode.</summary>
    private readonly string? _pagesDir;

    internal Action<Notice>? Changed { get; set; }
    internal Action<IReadOnlyList<string>, string>? Removed { get; set; }

    public NoticeStore(string? path, TimeProvider? time = null, int maxPerProject = MaxPerProject,
        int maxNotices = MaxNotices, long maxBytes = MaxBytes)
    {
        _path = path;
        _time = time ?? TimeProvider.System;
        _maxPerProject = Math.Max(1, maxPerProject);
        _maxNotices = Math.Max(1, maxNotices);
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
                    throw new InvalidOperationException($"notices.db is schema {version}; this daemon reads {SchemaVersion}");
            }
            Exec(db, "CREATE TABLE IF NOT EXISTS notices(seq INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL UNIQUE, notice_json TEXT NOT NULL)");
            Exec(db, $"PRAGMA user_version = {SchemaVersion}");
            using var read = db.CreateCommand();
            read.CommandText = "SELECT notice_json FROM notices ORDER BY seq";
            using var r = read.ExecuteReader();
            while (r.Read())
            {
                Notice? n;
                try { n = JsonSerializer.Deserialize<Notice>(r.GetString(0), Json); }
                catch (JsonException) { n = null; }
                if (n is null || string.IsNullOrEmpty(n.Id)) continue;
                _notices.Add(n with { Actions = n.Actions ?? [], From = n.From ?? new(null, null, null) });
            }
            _notices.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));
            _persistent = true;
            _pagesDir = Path.Combine(Path.GetDirectoryName(path)!, "notices");
        }
        catch (Exception ex)
        {
            _notices.Clear();
            ServerLog.Log($"notice store: {path} could not be opened ({ex.GetType().Name}: {ex.Message}); " +
                "keeping notices in memory for this daemon's life, the file is left as it is");
        }
    }

    public bool IsPersistent { get { lock (_lock) return _persistent; } }

    public int Count { get { lock (_lock) return _notices.Count; } }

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

    private static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Adds a notice, or — when one in the same project has the same <see cref="Notice.Key"/> — replaces
    /// it in place (same id, unread again, its pressed action cleared). Returns the stored notice and
    /// whether it replaced one.
    /// </summary>
    public (Notice Notice, bool Replaced) Post(Notice draft)
    {
        Notice stored;
        bool replaced;
        List<string> evicted;
        lock (_lock)
        {
            var now = Now;
            var at = draft.Key is null ? -1 : _notices.FindIndex(n => n.ProjectKey == draft.ProjectKey && n.Key == draft.Key);
            if (at >= 0)
            {
                var old = _notices[at];
                stored = draft with { Id = old.Id, CreatedAt = old.CreatedAt, UpdatedAt = now, ReadAt = null, Pressed = null, Resolved = null };
                _notices.RemoveAt(at);
                replaced = true;
            }
            else
            {
                stored = draft with { Id = "n-" + Guid.NewGuid().ToString("N")[..16], CreatedAt = now, UpdatedAt = now, ReadAt = null, Pressed = null, Resolved = null };
                replaced = false;
            }
            _notices.Add(stored);
            evicted = EvictLocked(stored);
        }
        Persist(stored);
        WritePage(stored);
        if (evicted.Count > 0) Removed?.Invoke(evicted, "over-cap");
        Changed?.Invoke(stored);
        return (stored, replaced);
    }

    private List<string> EvictLocked(Notice adding)
    {
        List<string> evicted = [];
        void Drop(Notice n, string why)
        {
            _notices.Remove(n);
            DeleteRow(n.Id);
            DeletePage(n.Id);
            evicted.Add(n.Id);
            ServerLog.Log($"notice store: {why}; removed {n.Id} ({n.ProjectKey}, {(n.ReadAt is null ? "unread" : "read")}, {n.CreatedAt:o})");
        }
        Notice? Oldest(Func<Notice, bool> scope) =>
            _notices.Where(n => n.Id != adding.Id && scope(n)).OrderBy(n => n.ReadAt is null ? 1 : 0).ThenBy(n => n.UpdatedAt).FirstOrDefault();

        while (_notices.Count(n => n.ProjectKey == adding.ProjectKey) > _maxPerProject
               && Oldest(n => n.ProjectKey == adding.ProjectKey) is { } v)
            Drop(v, $"over {_maxPerProject} notices in {adding.ProjectKey}");
        while ((_notices.Count > _maxNotices || _notices.Sum(n => (long)n.Bytes) > _maxBytes) && Oldest(_ => true) is { } v)
            Drop(v, "over the store's bounds");
        return evicted;
    }

    /// <summary>Marks notices read (by id, or every one in a project). Returns the ones that changed.</summary>
    public IReadOnlyList<Notice> MarkRead(IReadOnlyCollection<string>? ids, string? projectKey)
    {
        List<Notice> changed = [];
        lock (_lock)
        {
            var now = Now;
            for (var i = 0; i < _notices.Count; i++)
            {
                var n = _notices[i];
                if (n.ReadAt is not null || !Matches(n, ids, projectKey)) continue;
                _notices[i] = n with { ReadAt = now };
                changed.Add(_notices[i]);
            }
        }
        foreach (var n in changed) { Persist(n); Changed?.Invoke(n); }
        return changed;
    }

    /// <summary>
    /// Deletes notices (by id, or every one in a project). Returns the ids removed. <paramref name="reason"/>
    /// is what <see cref="Removed"/> announces: <c>dismissed</c> (the user's act) or <c>withdrawn</c> (the
    /// poster took it down) — a window showing the notice says which, rather than letting it vanish.
    /// </summary>
    public IReadOnlyList<string> Dismiss(IReadOnlyCollection<string>? ids, string? projectKey, Func<Notice, bool>? allow = null, string reason = "dismissed")
    {
        List<string> removed = [];
        lock (_lock)
        {
            foreach (var n in _notices.Where(n => Matches(n, ids, projectKey) && (allow?.Invoke(n) ?? true)).ToList())
            {
                _notices.Remove(n);
                DeleteRow(n.Id);
                DeletePage(n.Id);
                removed.Add(n.Id);
            }
        }
        if (removed.Count > 0) Removed?.Invoke(removed, reason);
        return removed;
    }

    /// <summary>Records the user's press of an action. Null when there is no such notice or action.</summary>
    public Notice? Press(string id, string actionId)
    {
        Notice updated;
        lock (_lock)
        {
            var at = _notices.FindIndex(n => n.Id == id);
            if (at < 0 || _notices[at].Actions.All(a => a.Id != actionId)) return null;
            var now = Now;
            updated = _notices[at] with
            {
                Pressed = new NoticePressed(actionId, now),
                ReadAt = _notices[at].ReadAt ?? now,
                Resolved = _notices[at].Resolved ?? new NoticeResolved("pressed", now),
            };
            _notices[at] = updated;
        }
        Persist(updated);
        Changed?.Invoke(updated);
        return updated;
    }

    /// <summary>
    /// Marks notices resolved (and read) with <paramref name="reason"/>: what each asked for no longer
    /// applies. One already resolved keeps its first reason. Returns the ones that changed.
    /// </summary>
    public IReadOnlyList<Notice> Resolve(IReadOnlyCollection<string> ids, string reason)
    {
        List<Notice> changed = [];
        if (ids.Count == 0) return changed;
        lock (_lock)
        {
            var now = Now;
            for (var i = 0; i < _notices.Count; i++)
            {
                var n = _notices[i];
                if (n.Resolved is not null || !ids.Contains(n.Id)) continue;
                _notices[i] = n with { Resolved = new NoticeResolved(reason, now), ReadAt = n.ReadAt ?? now };
                changed.Add(_notices[i]);
            }
        }
        foreach (var n in changed) { Persist(n); Changed?.Invoke(n); }
        return changed;
    }

    /// <summary>
    /// The notices a terminal posted that still ask something of the user (<see cref="InboxRule.IsOpen"/>), oldest
    /// first. Cheap enough for the input path: one pass under the lock, no copy when there are none.
    /// </summary>
    public IReadOnlyList<Notice> OpenFrom(string processId)
    {
        lock (_lock)
        {
            List<Notice>? found = null;
            foreach (var n in _notices)
                if (n.From.ProcessId == processId && InboxRule.IsOpen(n))
                    (found ??= []).Add(n);
            return found ?? (IReadOnlyList<Notice>)[];
        }
    }

    private static bool Matches(Notice n, IReadOnlyCollection<string>? ids, string? projectKey) =>
        ids is { Count: > 0 } ? ids.Contains(n.Id) : projectKey is not null && n.ProjectKey == projectKey;

    /// <summary>Newest first.</summary>
    public IReadOnlyList<Notice> List(string? projectKey = null, bool unreadOnly = false, int limit = MaxNotices)
    {
        lock (_lock)
            return _notices.Where(n => (projectKey is null || n.ProjectKey == projectKey) && (!unreadOnly || n.ReadAt is null))
                .OrderByDescending(n => n.UpdatedAt).Take(Math.Clamp(limit, 1, MaxNotices)).ToList();
    }

    public Notice? Get(string id)
    {
        lock (_lock) return _notices.FirstOrDefault(n => n.Id == id);
    }

    public bool HasUnread(string projectKey)
    {
        lock (_lock) return _notices.Any(n => n.ProjectKey == projectKey && n.ReadAt is null);
    }

    private void Persist(Notice n)
    {
        if (!_persistent) return;
        try
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO notices(id, notice_json) VALUES ($i, $j) ON CONFLICT(id) DO UPDATE SET notice_json = excluded.notice_json";
            cmd.Parameters.AddWithValue("$i", n.Id);
            cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(n, Json));
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            ServerLog.Log($"notice store: {n.Id} not saved ({ex.GetType().Name}); kept in memory");
        }
    }

    private void DeleteRow(string id)
    {
        if (!_persistent) return;
        try
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DELETE FROM notices WHERE id = $i";
            cmd.Parameters.AddWithValue("$i", id);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            ServerLog.Log($"notice store: removal of {id} not saved ({ex.GetType().Name})");
        }
    }

    /// <summary>
    /// The file an HTML notice's page was written to on this host, so the window opens it in the
    /// viewer as it would any report an agent wrote; null when there is none (no HTML, memory mode, or
    /// a write that failed — the window then shows the page from <c>notice.get</c>).
    /// </summary>
    public string? PagePathOf(Notice n)
    {
        if (n.Html is null || _pagesDir is null) return null;
        var file = Path.Combine(_pagesDir, n.Id + ".html");
        return File.Exists(file) ? file : null;
    }

    private void WritePage(Notice n)
    {
        if (_pagesDir is null) return;
        var file = Path.Combine(_pagesDir, n.Id + ".html");
        try
        {
            if (n.Html is null) { if (File.Exists(file)) File.Delete(file); return; }
            Directory.CreateDirectory(_pagesDir);
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, n.Html, new UTF8Encoding(false));
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"notice store: page of {n.Id} not written ({ex.GetType().Name}); the window shows it inline");
        }
    }

    private void DeletePage(string id)
    {
        if (_pagesDir is null) return;
        try { File.Delete(Path.Combine(_pagesDir, id + ".html")); }
        catch (Exception ex) { ServerLog.Log($"notice store: page of {id} not removed ({ex.GetType().Name})"); }
    }

    /// <summary>What a client is told about a notice.</summary>
    internal object Wire(Notice n, bool withHtml = true) => new
    {
        id = n.Id,
        projectKey = n.ProjectKey,
        projectName = n.ProjectName,
        kind = n.Kind,
        severity = n.Severity,
        category = n.Category,
        key = n.Key,
        title = n.Title,
        summary = n.Summary,
        body = n.Body,
        html = withHtml ? n.Html : null,
        hasHtml = n.Html is not null,
        htmlPath = PagePathOf(n),
        actions = n.Actions.Select(a => new { id = a.Id, label = a.Label, effect = a.Effect }).ToArray(),
        from = new { processId = n.From.ProcessId, name = n.From.Name, agent = n.From.Agent },
        createdAt = n.CreatedAt,
        updatedAt = n.UpdatedAt,
        readAt = n.ReadAt,
        pressed = n.Pressed is { } p ? new { actionId = p.ActionId, at = p.At } : null,
        resolved = n.Resolved is { } r ? new { reason = r.Reason, at = r.At } : null,
        routing = n.Routing,
    };
}
