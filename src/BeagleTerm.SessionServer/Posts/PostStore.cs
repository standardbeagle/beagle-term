using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// Everything posted to the user on this host (<see cref="Post"/>): each project's notices — status updates,
/// direct answers, "your action needed" — and every question an agent asked beside its terminal
/// (<c>surface_ask</c>, a form, an interview round), open or closed. One store, one lifecycle: kept until the
/// user reads and dismisses them, across reloads and daemon restarts. A post lives on the host whose terminal
/// posted it, keyed by that host's project key; the window merges hosts.
///
/// <para>
/// A post that only informs is deleted when dismissed or withdrawn. A post that asked (<see cref="InboxRule.WasQuestion"/>)
/// is closed instead — <c>dismissed</c> / <c>withdrawn</c>, or <c>answered</c> with the answer — and kept as the
/// record of what was asked and answered (what the review archive used to be).
/// </para>
/// <para>
/// Bounds: <see cref="MaxPerProject"/> per project, <see cref="MaxPosts"/> and <see cref="MaxBytes"/> in all (a
/// frame's page counted once per distinct page). Over a bound the oldest CLOSED-and-read post goes first, then the
/// oldest read, then the oldest unread — never the one being added — each logged and announced (<see cref="Removed"/>
/// with <c>over-cap</c>). A question that still waits for the user is never one of them (<see cref="StillWaits"/>): a project may
/// go over its bound with those, and over the store's own bounds a terminal's new post is refused (<see cref="PostStoreFull"/>).
/// Nothing leaves by age.
/// </para>
/// <para>
/// Persisted in <c>posts.db</c> (SQLite, WAL, unpooled). On first open it imports <c>notices.db</c> and
/// <c>reviews.db</c> (<see cref="PostImport"/>): read-only, in one transaction, verified by count, and only then
/// marked done — copy, never move. An import that fails at any stage rolls back and leaves the store running over
/// the old <c>notices.db</c> exactly as an older daemon would (pages in memory), and tries again next start.
/// A database that cannot be opened is left alone and the store runs in memory.
/// </para>
/// <para>
/// The text of a page in the file's <c>pages</c> table is not kept in memory: a post knows its hash and size, and
/// <see cref="HtmlOf"/>, <see cref="DataWithPage"/> and <see cref="PageOf"/> read it when somebody asks. A page the file does not have
/// (memory or legacy mode, a write that failed or has not happened yet) stays on its post until it does (<see cref="InFile"/>).
/// </para>
/// </summary>
internal sealed partial class PostStore
{
    /// <summary>What <see cref="Add(Post)"/> throws when only questions that still wait are left and there is no room for more.</summary>
    internal sealed class PostStoreFull() : InvalidOperationException("Too many questions wait for the user on this host")
    {
        internal const string Reason = "full";
    }

    internal const int MaxPerProject = 200;
    internal const int MaxPosts = 3000;
    internal const long MaxBytes = 192L * 1024 * 1024;
    internal const int SchemaVersion = 1;
    /// <summary>A notice page up to this size is in its row, as every build wrote it; a larger one is in <c>pages</c>.</summary>
    internal const int MaxPageInRow = 1024 * 1024;
    private const string ImportedMarker = "imported-legacy";
    /// <summary>In a file whose questions in words were read under the rule that they stay (<see cref="PutAwayReadQuestions"/>).</summary>
    private const string QuestionsStayMarker = "questions-in-words-stay";

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _lock = new();
    private readonly TimeProvider _time;
    private readonly int _maxPerProject;
    private readonly int _maxPosts;
    private readonly long _maxBytes;
    private readonly DiskSpaceGuard? _disk;
    /// <summary>Oldest first.</summary>
    private readonly List<Post> _posts = [];
    /// <summary>Where rows go: <c>posts.db</c>, or (an import that failed) the legacy <c>notices.db</c>; null in memory.</summary>
    private string? _dbPath;
    /// <summary>The row table and its JSON column: <c>posts.post_json</c>, or <c>notices.notice_json</c> in legacy mode.</summary>
    private string _table = "posts";
    private string _column = "post_json";
    private bool _persistent;

    /// <summary>Answers no terminal has acknowledged yet, beside the posts they answer (<see cref="SaveAnswer"/>).</summary>
    internal UnheardAnswers Answers { get; private set; } = new(null);
    /// <summary>Opens <c>posts.db</c>, for the tables beside the posts; null when the store runs in memory.</summary>
    internal Func<SqliteConnection>? OpenFile { get; }
    /// <summary>Where an HTML post's page is written for the viewer to open; null in memory mode.</summary>
    private readonly string? _pagesDir;

    /// <summary>
    /// Whether a process that has ended ran an agent that can be resumed: what it asked stays answerable
    /// (<see cref="ConversationFollow.AwaitsResume"/>).
    /// </summary>
    internal Func<string, bool> AwaitsResume { get; set; } = _ => false;
    /// <summary>Whether a process can hear an answer now: a terminal that runs, or a chat while it does.</summary>
    internal Func<string, bool> IsLive { get; set; } = _ => true;
    /// <summary>The backlog item a process runs, for what it posts (<see cref="Post.Work"/>).</summary>
    internal Func<string, PostWork?> WorkOf { get; set; } = _ => null;
    /// <summary>Whether an answer to a post goes on to a backlog item, since its agent has ended (<see cref="AnswerHandoff.Takes"/>).</summary>
    internal Func<Post, bool> HandsOn { get; set; } = _ => false;
    /// <summary>False while this daemon may not have every terminal yet (<see cref="ConversationFollow.Settled"/>): "not here" is not "ended".</summary>
    internal Func<bool> Settled { get; set; } = () => true;

    /// <summary>
    /// The ONE rule for whether an answer to <paramref name="n"/> reaches anyone: its poster runs, or was an agent that
    /// can be resumed (the answer waits for it). What a post offers (<see cref="TakesAnswer"/>) and what an answer to it
    /// is told both ask here. A surface's answer is judged where it is delivered (<see cref="AnswerDelivery.Deliver"/>).
    /// </summary>
    internal bool Hears(Post n) => IsOfItem(n) ||
        n.From.ProcessId is { } pid && (n.Surface is not null || IsLive(pid) || (n.OfAgent && AwaitsResume(pid)));

    /// <summary>BeagleTerm asks it for a backlog item: its answer goes to that, and only what becomes of the item takes it away.</summary>
    internal static bool IsOfItem(Post n) => n.Round?.Bind == ProgramQuestion.PostRound.BindItem;

    /// <summary>Whether the window offers a reply box on a post: it asks in plain words, and somebody may hear the reply.</summary>
    internal bool IsReplyable(Post n) => PostAsks.IsReplyable(n) && MayHear(n);

    /// <summary>Whether a post takes an answer now: an open question or a replyable post, and somebody may hear it.</summary>
    internal bool TakesAnswer(Post n) => PostAsks.TakesAnswer(n) && MayHear(n);

    /// <summary>
    /// How a post waits on the user, which is what its terminal is marked with: the ONE rule for "needs input" from a post.
    /// It waits from when it is posted until it is answered, dismissed or withdrawn, or nobody is left to hear an answer.
    /// Being read only takes the alarm off (<see cref="WaitNew"/> to <see cref="WaitSeen"/>): a question that was opened
    /// and closed again is still a question.
    /// </summary>
    internal string Waits(Post n) => !AwaitsAnswer(n) ? WaitNone : n.ReadAt is null && !Snoozed(n) ? WaitNew : WaitSeen;

    private bool AwaitsAnswer(Post n) =>
        n.InQueue && TakesAnswer(n) && !(n.Surface is { } s && Surfaces.SurfaceRecord.IsFinished(s.Kind, s.Data));

    /// <summary>
    /// Whether the user is done with a post on their lists (the Inbox's Needs you and To review, on every client): the ONE rule for
    /// what takes one off. One that only informs goes when it is read. One that asks for an answer or an act stays, opened or not,
    /// until it is answered, pressed or dismissed, or the user says so (<see cref="Post.ClearedAt"/>); its terminal stays marked even then.
    /// Either kind is off them while it is snoozed (<see cref="Snoozed"/>).
    /// </summary>
    internal bool Cleared(Post n) => Snoozed(n) || (StaysWhenRead(n) ? n.ClearedAt is not null : n.ReadAt is not null);

    /// <summary>Whether reading it leaves it on the user's lists.</summary>
    private bool StaysWhenRead(Post n) => AwaitsAnswer(n) || AwaitsAct(n) || StillBroken(n) || (InboxRule.AsksInWords(n) && InboxRule.IsOpen(n));

    /// <summary>An add-on that does not work: reading that mends nothing.</summary>
    private static bool StillBroken(Post n) => n.InQueue && n.State == Post.Open && n.Resolved is null && HostNotices.IsAddonFault(n);

    /// <summary>
    /// Whether a post is one of the user's "Needs you": <see cref="Capabilities.ProjectWork.NeedsYou"/>'s word on it, for a client that reads
    /// posts and not that list (the phone), and not put away.
    /// </summary>
    internal bool NeedsYou(Post n) => Capabilities.ProjectWork.NeedsYou.Of(n) is { } kind && kind != BeagleTerm.Capabilities.AttentionKinds.Notice && !Cleared(n);

    /// <summary>
    /// A call to act that nobody has seen to: by what it says it asks, else by its kind. News that says its terminal is blocked asks
    /// only while that terminal is there: nothing else ends it (<see cref="InboxRule"/> resolves calls to act by kind).
    /// </summary>
    private bool AwaitsAct(Post n) =>
        n.InQueue && n.State == Post.Open && n.Resolved is null && n.Pressed is null
        && (n.Demand is null ? InboxRule.AsksToAct(n) : Demands(n) && (InboxRule.AsksToAct(n) || n.From.ProcessId is null || MayHear(n)));

    private static bool Demands(Post n) => n.Demand is "decide" or "blocked";

    /// <summary>Not seen yet: its marks may move or flash.</summary>
    internal const string WaitNew = "new";
    /// <summary>Seen and still waiting: marked, with nothing moving.</summary>
    internal const string WaitSeen = "seen";
    internal const string WaitNone = "none";

    /// <summary>
    /// Whether the window offers a button of a post: one that opens something always works, one that only tells the poster
    /// does while it may hear. The one the user pressed stays, as the record of it.
    /// </summary>
    internal bool Offers(Post n, PostAction a) => !TellsPoster(n, a) || MayHear(n) || n.Pressed?.ActionId == a.Id;

    /// <summary>Whether all a button does is tell the terminal that posted it. BeagleTerm's own posts have none: it acts on them itself.</summary>
    internal static bool TellsPoster(Post n, PostAction a) => n.From.ProcessId is not null && a.Effect == "event";

    private bool MayHear(Post n) => Hears(n) || !Settled();

    /// <summary>What a window shows of the post changes when nobody hears its poster's answers any more.</summary>
    private static bool ShowsWhoHears(Post n) =>
        PostAsks.IsReplyable(n) || (n.InQueue && (Demands(n) || n.Actions.Any(a => TellsPoster(n, a))));

    internal Action<Post>? Changed { get; set; }
    internal Action<IReadOnlyList<Post>, string>? Removed { get; set; }

    /// <summary>Whether the store runs over the legacy <c>notices.db</c> because the import failed.</summary>
    public bool IsLegacyMode { get { lock (_lock) return _table == "notices"; } }

    /// <param name="path">The <c>posts.db</c> file; null keeps everything in memory.</param>
    /// <param name="legacy">The stores to import on first open (production); null imports nothing.</param>
    /// <param name="importStage">Test seam: called at each import stage; throwing fails the import there.</param>
    public PostStore(string? path, TimeProvider? time = null, int maxPerProject = MaxPerProject,
        int maxPosts = MaxPosts, long maxBytes = MaxBytes, PostLegacySources? legacy = null, DiskSpaceGuard? disk = null,
        Action<string>? importStage = null)
    {
        _time = time ?? TimeProvider.System;
        _maxPerProject = Math.Max(1, maxPerProject);
        _maxPosts = Math.Max(1, maxPosts);
        _maxBytes = Math.Max(64 * 1024, maxBytes);
        _disk = disk;
        if (path is null) return;
        _pagesDir = Path.Combine(Path.GetDirectoryName(path)!, "notices");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _dbPath = path;
            using (var db = Open())
            {
                Exec(db, "PRAGMA journal_mode = WAL");
                Exec(db, "PRAGMA synchronous = NORMAL");
                using (var v = db.CreateCommand())
                {
                    v.CommandText = "PRAGMA user_version";
                    var version = Convert.ToInt32(v.ExecuteScalar());
                    if (version > SchemaVersion)
                        throw new InvalidOperationException($"posts.db is schema {version}; this daemon reads {SchemaVersion}");
                }
                Exec(db, """
                    CREATE TABLE IF NOT EXISTS posts(seq INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL UNIQUE,
                      post_json TEXT NOT NULL, page_hash TEXT);
                    CREATE TABLE IF NOT EXISTS pages(hash TEXT PRIMARY KEY, body TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    """);
                UnheardAnswers.CreateTable(db);
                Exec(db, $"PRAGMA user_version = {SchemaVersion}");
                if (legacy is not null && !HasMarker(db) && !TryImport(db, legacy, importStage))
                {
                    // The old store stays live: rows keep going to notices.db, as before this build.
                    _dbPath = legacy.NoticesDb;
                    _table = "notices";
                    _column = "notice_json";
                }
            }
            if (_table == "notices") LoadLegacy();
            else Load();
            _persistent = _dbPath is not null;
            // Always posts.db, also while the rows still go to the old notices.db.
            OpenFile = () => Open(path);
            Answers = new UnheardAnswers(OpenFile) { Taken = AnnounceTaken };
            Answers.Recount();
        }
        catch (Exception ex)
        {
            _posts.Clear();
            _dbPath = null;
            ServerLog.Log($"post store: {path} could not be opened ({ex.GetType().Name}: {ex.Message}); " +
                "keeping posts in memory for this daemon's life, the file is left as it is");
        }
    }

    /// <summary>
    /// Reads the file again after a live upgrade: the server before this one went on recording answers after this one
    /// had loaded its posts, and a question it took an answer to must not be open here. What the file says wins; a post
    /// only this daemon has (one it could not save) stays. Posts that differ are announced.
    /// </summary>
    internal void Reload()
    {
        var changed = new List<Post>();
        Answers.Recount();
        lock (_lock)
        {
            if (!_persistent || _table != "posts") return;
            var before = _posts.ToDictionary(p => p.Id, StringComparer.Ordinal);
            try
            {
                var old = _posts.ToList();
                _posts.Clear();
                try { Load(); }
                catch { _posts.Clear(); _posts.AddRange(old); throw; }
            }
            catch (Exception ex)
            {
                ServerLog.Log($"post store: not read again after the upgrade ({ex.GetType().Name})");
                return;
            }
            foreach (var p in _posts)
                if (!before.TryGetValue(p.Id, out var was) || was.State != p.State || was.UpdatedAt != p.UpdatedAt || was.ReadAt != p.ReadAt || was.ClearedAt != p.ClearedAt || was.SnoozedUntil != p.SnoozedUntil || was.DismissedAt != p.DismissedAt || was.From != p.From)
                    changed.Add(p);
            var now = _posts.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            _posts.AddRange(before.Values.Where(p => !now.Contains(p.Id) && !_fromDisk.Contains(p.Id)));
            _posts.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));
        }
        foreach (var p in changed) Changed?.Invoke(p);
    }

    /// <summary>Ids that were read from the file: gone from it later means removed, not unsaved.</summary>
    private readonly HashSet<string> _fromDisk = new(StringComparer.Ordinal);

    /// <summary>When the file was last read whole: at the start, and again after a live upgrade.</summary>
    private DateTime _loadedAt;

    private void Load()
    {
        _loadedAt = Now;
        using var db = Open();
        var pages = new Dictionary<string, SavedPage>(StringComparer.Ordinal);
        using (var sizes = db.CreateCommand())
        {
            // octet_length asks the row's header: no page is read.
            sizes.CommandText = "SELECT hash, octet_length(body) FROM pages";
            using var r = sizes.ExecuteReader();
            while (r.Read()) pages[r.GetString(0)] = new SavedPage(r.GetString(0), r.GetInt32(1));
        }
        using (var read = db.CreateCommand())
        {
            read.CommandText = "SELECT post_json, page_hash FROM posts ORDER BY seq";
            using var r = read.ExecuteReader();
            while (r.Read())
                if (Parse(r.GetString(0)) is { } p)
                {
                    // A row with a page and no surface is a notice whose page was too large for the row.
                    if (p.Surface is null && p.Html is null && !r.IsDBNull(1) && pages.TryGetValue(r.GetString(1), out var own))
                        p = p with { SavedPage = own };
                    // An older daemon, back for a while, drops such a page from the file and leaves the copy written for the viewer.
                    // One with a body has no page: a file beside it is a left-over.
                    else if (p.Surface is null && p.Html is null && p.Body is null && ReadPage(p.Id) is { } kept)
                        p = p with { Html = kept };
                    else if (p.Surface is { PageHash: { } hash } s && pages.TryGetValue(hash, out var framed))
                        p = p with { Surface = s with { PageBytes = framed.Bytes } };
                    _posts.Add(p);
                    _fromDisk.Add(p.Id);
                }
        }
        _posts.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));
    }

    private void LoadLegacy()
    {
        if (_dbPath is null) return;
        if (!File.Exists(_dbPath))
        {
            // No notices.db to fall back to: create it as an older daemon would.
            using var create = Open();
            Exec(create, "CREATE TABLE IF NOT EXISTS notices(seq INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL UNIQUE, notice_json TEXT NOT NULL)");
            Exec(create, $"PRAGMA user_version = {PostImport.LegacySchemaVersion}");
            return;
        }
        _posts.AddRange(PostImport.ReadNotices(_dbPath));
        _posts.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));
        ServerLog.Log($"post store: running over the legacy {_dbPath} ({_posts.Count} posts); closed reviews stay in reviews.db until the import succeeds");
    }

    /// <summary>
    /// Once per file, when this daemon has every terminal and nobody else writes the file. An update that asked in words used to leave
    /// the user's lists when it was read, and typing the answer in its terminal only read it, so nothing in the file says which were
    /// answered. They stay off the lists, as the user knew them.
    /// </summary>
    /// <remarks>Only what was read before this daemon had the file: what the user opened since was read under the new rule.</remarks>
    internal void PutAwayReadQuestions()
    {
        List<(int At, Post Post)> away = [];
        lock (_lock)
        {
            if (!_persistent || _table != "posts") return;
            try
            {
                using var db = Open();
                if (HasMarker(db, QuestionsStayMarker)) return;
                using var tx = db.BeginTransaction();
                for (var i = 0; i < _posts.Count; i++)
                    if (_posts[i] is { ReadAt: { } read, ClearedAt: null } n && read < _loadedAt && InboxRule.IsToAnswer(n) && InboxRule.IsOpen(n))
                        away.Add((i, n with { ClearedAt = read }));
                foreach (var (_, n) in away) WriteRow(db, tx, n);
                using (var mark = db.CreateCommand())
                {
                    mark.Transaction = tx;
                    mark.CommandText = "INSERT OR IGNORE INTO meta(key, value) VALUES($k, $v)";
                    mark.Parameters.AddWithValue("$k", QuestionsStayMarker);
                    mark.Parameters.AddWithValue("$v", $"{_time.GetUtcNow():o} put away={away.Count}");
                    mark.ExecuteNonQuery();
                }
                tx.Commit();
            }
            catch (SqliteException ex)
            {
                // The next start does it. Until then those questions are listed; nothing is lost.
                ServerLog.Log($"post store: questions read before were not put away ({ex.Message})");
                return;
            }
            foreach (var (at, n) in away) _posts[at] = n;
        }
        foreach (var (_, n) in away) Changed?.Invoke(n);
    }

    private static bool HasMarker(SqliteConnection db, string marker = ImportedMarker)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", marker);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>
    /// Copies the legacy stores into <c>posts.db</c>: read both (stage <c>read</c>), write every row and page in one
    /// transaction (stage <c>written</c>), verify the count (stage <c>verified</c>), write the marker, commit. Any
    /// failure rolls the whole import back, logs why, and returns false. The legacy files are only ever read.
    /// </summary>
    private bool TryImport(SqliteConnection db, PostLegacySources legacy, Action<string>? stage)
    {
        try
        {
            var notices = PostImport.ReadNotices(legacy.NoticesDb);
            var (reviews, pageOf, pages) = PostImport.ReadReviews(legacy.ReviewsDb);
            stage?.Invoke("read");
            var posts = notices.Concat(reviews.Select(e => PostImport.FromReview(e, pageOf.GetValueOrDefault(e.ArchiveId), legacy.ProjectOf)))
                .GroupBy(p => p.Id).Select(g => g.First()).OrderBy(p => p.CreatedAt).ToList();
            using var tx = db.BeginTransaction();
            Exec(db, "DELETE FROM posts; DELETE FROM pages;", tx);
            foreach (var (hash, body) in pages)
            {
                using var p = db.CreateCommand();
                p.Transaction = tx;
                p.CommandText = "INSERT OR IGNORE INTO pages(hash, body) VALUES($h, $b)";
                p.Parameters.AddWithValue("$h", hash);
                p.Parameters.AddWithValue("$b", body);
                p.ExecuteNonQuery();
            }
            foreach (var post in posts)
            {
                using var ins = db.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO posts(id, post_json, page_hash) VALUES($i, $j, $h)";
                ins.Parameters.AddWithValue("$i", post.Id);
                ins.Parameters.AddWithValue("$j", JsonSerializer.Serialize(post, Json));
                ins.Parameters.AddWithValue("$h", (object?)post.Surface?.PageHash ?? DBNull.Value);
                ins.ExecuteNonQuery();
            }
            stage?.Invoke("written");
            using (var count = db.CreateCommand())
            {
                count.Transaction = tx;
                count.CommandText = "SELECT COUNT(*) FROM posts";
                var n = Convert.ToInt32(count.ExecuteScalar());
                if (n != posts.Count) throw new InvalidOperationException($"wrote {n} of {posts.Count} posts");
            }
            stage?.Invoke("verified");
            using (var mark = db.CreateCommand())
            {
                mark.Transaction = tx;
                mark.CommandText = "INSERT INTO meta(key, value) VALUES($k, $v)";
                mark.Parameters.AddWithValue("$k", ImportedMarker);
                mark.Parameters.AddWithValue("$v", $"{_time.GetUtcNow():o} notices={notices.Count} reviews={reviews.Count}");
                mark.ExecuteNonQuery();
            }
            tx.Commit();
            ServerLog.Log($"post store: imported {notices.Count} notice(s) and {reviews.Count} closed review(s); " +
                "notices.db and reviews.db are left in place, unchanged");
            return true;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"post store: the import of notices.db/reviews.db failed ({ex.GetType().Name}: {ex.Message}); " +
                "nothing was written to posts.db, the old stores stay live, it is tried again next start");
            return false;
        }
    }

    public bool IsPersistent { get { lock (_lock) return _persistent; } }

    public int Count { get { lock (_lock) return _posts.Count; } }

    private SqliteConnection Open() => Open(_dbPath);

    private static SqliteConnection Open(string? path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false,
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

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Posted again in its own place within the last second: a press that does not say which version it was made on
    /// (a client from before <c>seen</c>) may have been meant for the one before.
    /// </summary>
    internal bool JustReplaced(Post p) => p.PostedAt is { } at && at > p.CreatedAt && Now - at < TimeSpan.FromSeconds(1);

    private static readonly AsyncLocal<string?> Acting = new();

    /// <summary>
    /// The client the user is acting on for the rest of this call (<see cref="ClientKinds"/>), so whatever the call
    /// resolves — an answer through any delivery path, a press, a dismissal — records where it was done. The handler
    /// that took the user's request sets it (<see cref="ActAs"/>); nothing on the wire can.
    /// </summary>
    internal static string? ActingOn => Acting.Value;

    /// <summary>Sets <see cref="ActingOn"/> for the caller's async flow until the returned scope is disposed.</summary>
    internal static IDisposable ActAs(string? on)
    {
        var prior = Acting.Value;
        Acting.Value = on;
        return new Restore(prior);
    }

    private sealed class Restore(string? prior) : IDisposable
    {
        public void Dispose() => Acting.Value = prior;
    }

    /// <summary>A post read back (or imported) made whole: lists never null, a thread always named.</summary>
    internal static Post Normalize(Post p) => p with
    {
        Actions = p.Actions ?? [],
        From = p.From ?? new(null, null, null),
        State = string.IsNullOrEmpty(p.State) ? Post.Open : p.State,
    };

    private static Post? Parse(string json)
    {
        try
        {
            var p = JsonSerializer.Deserialize<Post>(json, Json);
            return p is null || string.IsNullOrEmpty(p.Id) ? null : Normalize(p);
        }
        catch (JsonException ex)
        {
            ServerLog.Log($"post store: skipped an unreadable row ({ex.Message})");
            return null;
        }
    }

    // ---- surface content --------------------------------------------------------------------------

    /// <summary>
    /// A surface's display as a post holds it: a frame's page taken out of the data and held once by its hash.
    /// </summary>
    public PostSurface InternSurface(string id, string kind, string placement, JsonElement data, JsonElement actions)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("html", out var h) || h.ValueKind != JsonValueKind.String)
            return new PostSurface(id, kind, placement, data.Clone(), actions.Clone());
        var obj = JsonNode.Parse(data.GetRawText())!.AsObject();
        obj.Remove("html");
        var html = h.GetString()!;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(html))).ToLowerInvariant();
        lock (_lock)
            html = _posts.Find(p => p.Surface is { UnsavedPage: not null } s && s.PageHash == hash)?.Surface!.UnsavedPage ?? html;
        return new PostSurface(id, kind, placement, JsonSerializer.SerializeToElement(obj), actions.Clone(), hash)
        {
            UnsavedPage = html, PageBytes = Encoding.UTF8.GetByteCount(html),
        };
    }

    /// <summary>A surface post's data with its page put back (<c>data.html</c>), for a client that renders it whole.</summary>
    public JsonElement DataWithPage(PostSurface s)
    {
        if ((s.UnsavedPage ?? (s.PageHash is { } hash ? ReadSaved(hash) : null)) is not { } html || JsonNode.Parse(s.Data.GetRawText()) is not JsonObject obj) return s.Data;
        obj["html"] = html;
        return JsonSerializer.SerializeToElement(obj);
    }

    /// <summary>A notice's own page, from the file when that holds it; null when it has none, or was removed since <paramref name="n"/> was read.</summary>
    internal string? HtmlOf(Post n) => n.Html ?? (n.SavedPage is { } saved ? ReadSaved(saved.Hash) : null);

    /// <summary>Whether a post shows the page with this hash: a surface's, or a notice's own.</summary>
    internal bool ShowsPage(string hash) => Showing(hash) is not null;

    /// <summary>The page with this hash, when a post shows it (<c>page.read</c>).</summary>
    internal string? PageOf(string hash) =>
        Showing(hash) is not { } p ? null : p.Surface?.PageHash == hash ? p.Surface.UnsavedPage ?? ReadSaved(hash) : HtmlOf(p);

    /// <summary>One that has the text before one that has it in the file.</summary>
    private Post? Showing(string hash)
    {
        lock (_lock)
            return _posts.Find(p => p.Surface is { UnsavedPage: not null } s && s.PageHash == hash)
                ?? _posts.Find(p => p.Surface?.PageHash == hash || p.HtmlHash == hash);
    }

    /// <summary>
    /// A page's text from the file. Not under the lock, for a large page takes a while: one statement reads one state of the file, so a
    /// page that is removed meanwhile comes whole or not at all.
    /// </summary>
    private string? ReadSaved(string hash)
    {
        if (!_persistent || _table != "posts") return null;
        try
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT body FROM pages WHERE hash = $h";
            cmd.Parameters.AddWithValue("$h", hash);
            return cmd.ExecuteScalar() as string;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"post store: a page was not read ({ex.GetType().Name})");
            return null;
        }
    }

    // ---- writes ----------------------------------------------------------------------------------

    /// <summary>
    /// Adds a post, or — when one in the same project has the same <see cref="Post.Key"/> — replaces it in place
    /// (same id, open, unread again, its press and answer cleared). Returns the stored post and whether it replaced one.
    /// </summary>
    public (Post Post, bool Replaced) Add(Post draft)
    {
        var stored = Add(draft, out var before);
        return (stored, before is not null);
    }

    /// <summary><see cref="Add(Post)"/>, with the post it replaced as it was; null when it replaced none.</summary>
    /// <param name="answer">Its answer, when it was given before there was a post: it is added as answered, and never as a question.</param>
    internal Post Add(Post draft, out Post? before, PostAnswer? answer = null)
    {
        before = null;
        Post stored;
        List<Post> evicted;
        bool full;
        draft = draft with { Work = draft.From.ProcessId is { } poster ? WorkOf(poster) : draft.Work };
        lock (_lock)
        {
            var now = Now;
            var at = draft.Key is null ? -1 : _posts.FindIndex(n => n.ProjectKey == draft.ProjectKey && n.Key == draft.Key);
            if (at >= 0)
            {
                var old = _posts[at];
                // An errand to another place, or one asked again after it ended, is another thing to do: the user did not put that off.
                var putOff = draft.Errand is null || (draft.Errand.Url == old.Errand?.Url && ErrandWaits(old)) ? SnoozedUntil(old) : null;
                stored = draft with { Id = old.Id, CreatedAt = old.CreatedAt, UpdatedAt = now, PostedAt = now, ReadAt = putOff is null ? null : old.ReadAt, ClearedAt = null, SnoozedUntil = putOff, Pressed = null, Resolved = null, Answer = null, State = Post.Open, DismissedAt = null, AskedBefore = AskersBefore(old, draft) };
                _posts.RemoveAt(at);
                before = old;
            }
            else
            {
                stored = draft with { Id = string.IsNullOrEmpty(draft.Id) ? NewId() : draft.Id, CreatedAt = now, UpdatedAt = now, PostedAt = now, ReadAt = null, ClearedAt = null, SnoozedUntil = null, Pressed = null, Resolved = null, Answer = null, State = Post.Open, DismissedAt = null };
            }
            if (answer is not null)
                stored = stored with { Answer = answer, State = Post.Answered, ReadAt = now, Resolved = new PostResolved(InboxRule.Answered, answer.At) };
            _posts.Add(stored);
            evicted = EvictLocked(stored);
            // BeagleTerm's own posts are few and keyed; what terminals post is what the bounds are for.
            full = answer is null && stored.From.ProcessId is not null && OverBoundsLocked();
            if (full)
            {
                _posts.Remove(stored);
                if (before is not null) _posts.Insert(Math.Min(at, _posts.Count), before);
            }
        }
        if (full)
        {
            if (evicted.Count > 0) Removed?.Invoke(evicted, "over-cap");
            ServerLog.Log($"post store: full of questions that wait for the user; refused one from {stored.From.ProcessId}");
            throw new PostStoreFull();
        }
        Persist(stored);
        WritePage(stored);
        if (evicted.Count > 0) Removed?.Invoke(evicted, "over-cap");
        Changed?.Invoke(stored);
        return stored;
    }

    /// <summary>Who asked under this key before <paramref name="next"/> does, latest last.</summary>
    private static IReadOnlyList<string>? AskersBefore(Post old, Post next)
    {
        const int kept = 8;
        List<string> before = [.. (old.AskedBefore ?? []).Append(old.From.ProcessId ?? "").Where(p => p.Length > 0 && p != next.From.ProcessId).Distinct().TakeLast(kept)];
        return before.Count > 0 ? before : null;
    }

    /// <summary>
    /// Changes one post in place (a Program Question round updated by its key, its binding's start time): the change
    /// returns the new post, or null to leave it. Persisted and announced like any other change.
    /// </summary>
    public Post? Update(string id, Func<Post, Post?> change)
    {
        Post updated;
        lock (_lock)
        {
            var at = _posts.FindIndex(n => n.Id == id);
            if (at < 0 || change(_posts[at]) is not { } next) return null;
            updated = next with { Id = _posts[at].Id, UpdatedAt = Now };
            _posts[at] = updated;
        }
        Persist(updated);
        Changed?.Invoke(updated);
        return updated;
    }

    internal static string NewId() => "n-" + Guid.NewGuid().ToString("N")[..16];

    /// <summary>A question nobody has dealt with, whose asker may still hear: only its own end takes it away, never a bound.</summary>
    internal static bool StillWaits(Post n) =>
        InboxRule.IsQuestion(n) && n.InQueue && n.State == Post.Open && n.Answer is null && n.Pressed is null && n.Resolved is null
        && (n.Round is null || !ProgramQuestion.RoundState.IsClosed(n));

    /// <summary>
    /// Whether this is the version the user acted on: the one posted at <paramref name="postedAt"/>. Another posted since under its key
    /// has its id and was not seen. Null is a client that does not say, and means whatever stands there.
    /// Model: <c>tests/Statewalk/models/post-clear-race.kdl</c>.
    /// </summary>
    internal static bool IsVersion(Post n, DateTime? postedAt) => postedAt is not { } at || at == (n.PostedAt ?? n.CreatedAt);

    private bool OverBoundsLocked() => _posts.Count > _maxPosts || TotalBytesLocked() > _maxBytes;

    private List<Post> EvictLocked(Post adding)
    {
        List<Post> evicted = [];
        void Drop(Post n, string why)
        {
            _posts.Remove(n);
            DeleteRow(n.Id);
            DeletePage(n.Id);
            evicted.Add(n);
            ServerLog.Log($"post store: {why}; removed {n.Id} ({n.ProjectKey}, {n.State}, {(n.ReadAt is null ? "unread" : "read")}, {n.CreatedAt:o})");
        }
        // Closed and read first, then read, then the rest; the oldest of each first.
        // A question in words that was read and still waits goes no sooner than what nobody has read, and neither does what is put off.
        int Rank(Post n) => n.ReadAt is null || Snoozed(n) || (n.ClearedAt is null && InboxRule.IsToAnswer(n) && InboxRule.IsOpen(n)) ? 2 : n.State != Post.Open || n.Resolved is not null || !n.InQueue ? 0 : 1;
        Post? Oldest(Func<Post, bool> scope) =>
            _posts.Where(n => n.Id != adding.Id && !StillWaits(n) && !AnswerWaits(n) && !ErrandWaits(n) && !ConversationFollow.IsUndecided(n) && scope(n)).OrderBy(Rank).ThenBy(n => n.UpdatedAt).FirstOrDefault();

        while (_posts.Count(n => n.ProjectKey == adding.ProjectKey) > _maxPerProject
               && Oldest(n => n.ProjectKey == adding.ProjectKey) is { } v)
            Drop(v, $"over {_maxPerProject} posts in {adding.ProjectKey}");
        while (OverBoundsLocked() && Oldest(_ => true) is { } v)
            Drop(v, "over the store's bounds");
        return evicted;
    }

    private long TotalBytesLocked()
    {
        long total = 0;
        var counted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in _posts)
        {
            total += n.Bytes;
            if (n.Surface is { PageHash: { } h, PageBytes: { } bytes } && counted.Add(h)) total += bytes;
        }
        return total;
    }

    /// <summary>Test seam: the bytes counted against <see cref="MaxBytes"/>.</summary>
    internal long TotalBytes { get { lock (_lock) return TotalBytesLocked(); } }

    /// <summary>
    /// Marks posts read (by id, or every one in a project): seen, or with <paramref name="clear"/> also taken off the user's lists
    /// (<see cref="Cleared"/>). Returns the ones that changed. <paramref name="allow"/> is asked under the lock, about the post as it is then.
    /// </summary>
    public IReadOnlyList<Post> MarkRead(IReadOnlyCollection<string>? ids, string? projectKey, bool clear = false, Func<Post, bool>? allow = null)
    {
        List<Post> changed = [], kept = [];
        lock (_lock)
        {
            var now = Now;
            for (var i = 0; i < _posts.Count; i++)
            {
                var n = _posts[i];
                if (!Matches(n, ids, projectKey) || allow?.Invoke(n) == false) continue;
                // What only the user can do elsewhere is not put away, only done or put off.
                var clears = clear && !ErrandWaits(n);
                if (clear && !clears && n.ReadAt is not null) kept.Add(n);
                if (n.ReadAt is not null && (!clears || n.ClearedAt is not null)) continue;
                _posts[i] = n with { ReadAt = n.ReadAt ?? now, ClearedAt = clears ? n.ClearedAt ?? now : n.ClearedAt, SnoozedUntil = clears ? null : n.SnoozedUntil };
                changed.Add(_posts[i]);
            }
        }
        foreach (var n in changed) { Persist(n); Changed?.Invoke(n); }
        // An older window took it off its own lists already.
        foreach (var n in kept) Changed?.Invoke(n);
        // One whose poster has ended was kept for the user to see (InboxRule's PosterGone), and has been seen.
        foreach (var pid in changed.Where(n => (PostAsks.TakesAnswer(n) || (InboxRule.AsksInWords(n) && InboxRule.IsOpen(n))) && !MayHear(n)).Select(n => n.From.ProcessId).OfType<string>().Distinct().ToList())
            PosterGone(pid);
        return changed;
    }

    /// <summary>
    /// The user dismissed, or the poster withdrew, posts (by id, or every one in a project). One that only informed
    /// is deleted, except a <see cref="Post.Standing"/> one the user dismissed, which is kept closed; one that asked, or an errand that was done, is closed
    /// (<c>dismissed</c> / <c>withdrawn</c>) and kept as the record of the question — an answered one keeps its state and
    /// only leaves the queue. Returns every post that left the queue, as it was. <see cref="Removed"/> announces the deleted ones with
    /// <paramref name="reason"/>; the closed ones are announced as changed.
    /// </summary>
    public IReadOnlyList<Post> Dismiss(IReadOnlyCollection<string>? ids, string? projectKey, Func<Post, bool>? allow = null, string reason = "dismissed")
    {
        List<Post> removed = [], closed = [], left = [], kept = [], putAway = [];
        lock (_lock)
        {
            var now = Now;
            foreach (var n in _posts.Where(n => Matches(n, ids, projectKey) && (allow?.Invoke(n) ?? true)).ToList())
            {
                // Its item waits for the answer all the same, and shows it: this only takes it off the lists.
                if (reason == "dismissed" && IsOfItem(n) && StillWaits(n))
                {
                    var away = n with { ReadAt = n.ReadAt ?? now, ClearedAt = n.ClearedAt ?? now, SnoozedUntil = null };
                    _posts[_posts.IndexOf(n)] = away;
                    putAway.Add(away);
                    left.Add(n);
                    continue;
                }
                if (reason == "dismissed" && ErrandWaits(n)) { kept.Add(n); continue; }
                if (InboxRule.WasQuestion(n) || ErrandWasDone(n) || (n.Standing && reason != "withdrawn"))
                {
                    if (!n.InQueue) continue;
                    // An answered (or otherwise closed) one keeps its state and only leaves the queue.
                    var c = n with
                    {
                        State = n.State != Post.Open ? n.State : reason == "withdrawn" ? Post.Withdrawn : Post.Dismissed,
                        ReadAt = n.ReadAt ?? now,
                        Resolved = n.Resolved ?? new PostResolved(reason, now, ActingOn),
                        DismissedAt = now,
                        DismissedOn = ActingOn,
                    };
                    _posts[_posts.IndexOf(n)] = c;
                    closed.Add(c);
                    ServerLog.Log($"post store: question {n.Id} {reason}{(ActingOn is { } on ? $" on {on}" : "")} (was {n.State}{(n.Resolved is { } r ? $", {r.Reason}" : "")})");
                    left.Add(n);
                    continue;
                }
                _posts.Remove(n);
                DeleteRow(n.Id);
                DeletePage(n.Id);
                removed.Add(n);
                left.Add(n);
            }
        }
        foreach (var c in closed.Concat(putAway)) { Persist(c); Changed?.Invoke(c); }
        // As in MarkRead: an older window has dropped it.
        foreach (var n in kept) Changed?.Invoke(n);
        if (removed.Count > 0) Removed?.Invoke(removed, reason);
        return left;
    }

    /// <summary>Deletes posts outright, whatever they asked (a project the user forgot). Returns how many went.</summary>
    public int Forget(IReadOnlyCollection<string> ids)
    {
        List<Post> removed = [];
        lock (_lock)
        {
            foreach (var n in _posts.Where(n => ids.Contains(n.Id)).ToList())
            {
                _posts.Remove(n);
                DeleteRow(n.Id);
                DeletePage(n.Id);
                removed.Add(n);
                if (StillWaits(n)) ServerLog.Log($"post store: question {n.Id} forgotten unanswered with its project ({n.ProjectKey})");
            }
        }
        if (removed.Count > 0) Removed?.Invoke(removed, "forgotten");
        return removed.Count;
    }

    /// <summary>Records the user's press of an action. Null when there is no such post or action.</summary>
    /// <param name="said">What came of it, where the daemon did it itself (<see cref="PostPressed.Said"/>).</param>
    /// <param name="asked">As in <see cref="SaveAnswer"/>: null too when the post asks something else by now.</param>
    public Post? Press(string id, string actionId, string? said = null, Post? asked = null)
    {
        Post updated;
        lock (_lock)
        {
            var at = _posts.FindIndex(n => n.Id == id);
            if (at < 0 || _posts[at].Actions.All(a => a.Id != actionId) || ChangedLocked(id, asked)) return null;
            var now = Now;
            updated = _posts[at] with
            {
                Pressed = new PostPressed(actionId, now, said),
                ReadAt = _posts[at].ReadAt ?? now,
                Resolved = _posts[at].Resolved ?? new PostResolved("pressed", now, ActingOn),
            };
            _posts[at] = updated;
        }
        Persist(updated);
        Changed?.Invoke(updated);
        return updated;
    }

    /// <summary>
    /// Records the user's answer: answered, read, resolved <c>answered</c>. Null when there is no such post, or it
    /// already has an answer — a post is answered once.
    /// </summary>
    /// <param name="asked">As in <see cref="SaveAnswer"/>.</param>
    public Post? RecordAnswer(string id, PostAnswer answer, Post? asked = null)
    {
        Post updated;
        lock (_lock)
        {
            if (ChangedLocked(id, asked) || AnsweredLocked(id, answer) is not { } next) return null;
            updated = next;
            _posts[_posts.FindIndex(n => n.Id == id)] = updated;
        }
        Persist(updated);
        Changed?.Invoke(updated);
        return updated;
    }

    private bool ChangedLocked(string? id, Post? asked) =>
        asked is not null && _posts.FirstOrDefault(n => n.Id == id)?.StillAsks(asked) != true;

    private Post? AnsweredLocked(string id, PostAnswer answer)
    {
        if (_posts.FirstOrDefault(n => n.Id == id) is not { Answer: null } post) return null;
        var now = Now;
        return post with
        {
            Answer = answer with { At = now },
            State = Post.Answered,
            ReadAt = post.ReadAt ?? now,
            Resolved = new PostResolved(InboxRule.Answered, now, ActingOn),
            UpdatedAt = now,
        };
    }

    /// <summary>
    /// Records the user's answer before anyone is told of it: the act for <paramref name="owner"/>
    /// (<see cref="UnheardAnswers"/>) and the answer on post <paramref name="postId"/> (when it is still open) commit
    /// together, synced to disk, with the id the answer came under (<paramref name="taken"/>), or none does and the caller refuses the answer. The caller announces
    /// <paramref name="answered"/> (<see cref="Announce"/>) once the act is queued. Below the disk's free-space floor it
    /// is still tried: an answer is small, and refusing one to save space would cost more. Over a store that runs in
    /// memory it is recorded there, as every post is.
    /// </summary>
    /// <param name="asked">
    /// The post the answer was checked against. Its poster may have changed it since (same key, new question), or it was closed:
    /// the answer is not for what stands there now, and nothing is saved (<c>Changed</c>, <see cref="Post.StillAsks"/>).
    /// </param>
    internal UnheardAnswers.AddResult SaveAnswer(string owner, Surfaces.SurfaceEvent e, string? postId, PostAnswer answer,
        Func<string, bool> isLive, out Post? answered, MailboxStore.Taken? taken = null, Post? asked = null)
    {
        answered = null;
        lock (_lock)
        {
            if (ChangedLocked(postId, asked)) return UnheardAnswers.AddResult.Changed;
            var next = postId is null ? null : AnsweredLocked(postId, answer);
            if (Answers.IsDurable)
            {
                var result = Answers.Add(owner, e, isLive, (db, tx) =>
                {
                    if (next is not null && _persistent && _table == "posts") WriteRow(db, tx, next);
                    if (taken is not null) MailboxStore.SaveTaken(db, tx, taken, Now);
                });
                if (result != UnheardAnswers.AddResult.Added) return result;
            }
            if (next is not null) _posts[_posts.FindIndex(n => n.Id == next.Id)] = next;
            answered = next;
        }
        if (answered is not null && _table == "notices") Persist(answered);
        return UnheardAnswers.AddResult.Added;
    }

    /// <summary>
    /// What <paramref name="owner"/> was answered went on to a backlog item: the posts say so, and the acts kept for it go, in one
    /// transaction. Null when it could not be saved; otherwise the posts that changed, for the caller to <see cref="Announce"/>.
    /// </summary>
    internal IReadOnlyList<Post>? HandOn(string owner, IReadOnlyCollection<string> acts, IReadOnlyCollection<string> posts, PostHanded to)
    {
        lock (_lock)
        {
            List<Post> changed = [.. _posts.Where(p => posts.Contains(p.Id)).Select(p => p with { Handed = to, UpdatedAt = Now })];
            if (!Answers.HandOn(owner, acts, (db, tx) =>
                {
                    if (_persistent && _table == "posts") foreach (var p in changed) WriteRow(db, tx, p);
                })) return null;
            foreach (var p in changed) _posts[_posts.FindIndex(x => x.Id == p.Id)] = p;
            return changed;
        }
    }

    /// <summary>
    /// Whether the user answered it, or pressed its button, and nobody has taken that yet: its agent has not read it, no backlog item
    /// has it, or nobody was left to hear it at all.
    /// </summary>
    internal bool Untaken(Post n)
    {
        if (n is not { Handed: null, From.ProcessId: { } asker } || (n.Answer is null && n.Pressed is null)) return false;
        if (n.Answer is { NeverHeard: true }) return true;
        // A reply in plain words is a message: whether it was read is the mailbox's to say.
        if (n.Answer is { Via: "mailbox" } reply) return reply.MailId is { } id && ReplyWaits(id);
        return Answers.OldestWaiting(asker, n.AnswerThread) is { } since && (n.Answer is not { } a || a.At >= since);
    }

    /// <summary>Its answer is on disk for whoever takes it, and is quoted with it then: no bound takes it away.</summary>
    private bool AnswerWaits(Post n) =>
        n is { Handed: null, From.ProcessId: { } asker } && (n.Answer is not null || n.Pressed is not null) && Answers.OldestWaiting(asker, n.AnswerThread) is not null;

    /// <summary>Windows show an answer as waiting until it is taken: they are told that these were.</summary>
    private void AnnounceTaken(IReadOnlyList<(string Owner, string Surface)> threads)
    {
        foreach (var (owner, thread) in threads)
            if (LastIn(owner, thread) is { } p && (p.Answer is not null || p.Pressed is not null)) Announce(p);
    }

    /// <summary>The same for replies in plain words, by their messages.</summary>
    internal void RepliesRead(IReadOnlyList<string> mailIds)
    {
        foreach (var p in List(filter: p => p.Answer?.MailId is { } id && mailIds.Contains(id))) Announce(p);
    }

    /// <summary>Whether a reply is still unread in its asker's mailbox, by the message's id.</summary>
    internal Func<string, bool> ReplyWaits { get; set; } = _ => false;

    /// <summary>What an ended process left: the user's acts it has not heard, and what it posted that still asks something.</summary>
    internal sealed record Waiting(IReadOnlyList<Surfaces.SurfaceEvent> Answers, IReadOnlyList<Post> Open)
    {
        internal bool Any => Answers.Count + Open.Count > 0;
    }

    /// <summary>Whether a post that still waits for the user leads them to <paramref name="processId"/>, whoever posted it (<see cref="Post.IsAbout"/>).</summary>
    internal bool LeadsTo(string processId)
    {
        lock (_lock) return _posts.Any(p => InboxRule.IsOpen(p) && p.IsAbout(processId));
    }

    /// <summary>
    /// What waits for <paramref name="processId"/>; null when it cannot be read now. Not an update that asked in words and was put
    /// away: whoever resumes its agent is not told to wait for that.
    /// </summary>
    internal Waiting? WaitingOf(string processId)
    {
        IReadOnlyList<Surfaces.SurfaceEvent>? answers = Answers.IsDurable ? Answers.Read(processId) : [];
        return answers is null ? null : new Waiting(answers, [.. OpenFrom(processId).Where(p => p.OfAgent && !(p.ClearedAt is not null && InboxRule.IsToAnswer(p)))]);
    }

    /// <summary>Whether another process asked again, under its key, what <paramref name="processId"/> had asked: whoever resumes that agent is told so.</summary>
    internal bool WasReplaced(string processId)
    {
        lock (_lock) return _posts.Exists(p => p.From.ProcessId != processId && p.AskedBefore?.Contains(processId) == true);
    }

    /// <summary>
    /// What <paramref name="from"/> has in the queue, or asked and has not heard the end of, is posted by <paramref name="to"/>,
    /// the process that resumed its agent, together with the acts it has not heard, in one transaction. A question whose thread
    /// <paramref name="to"/> has since asked something else in is taken back. Called by
    /// <see cref="Surfaces.SurfaceStore.Follow"/>, under the gate answers are saved in. Null when it could not be saved;
    /// otherwise the posts that changed, for the caller to <see cref="Announce"/>.
    /// </summary>
    internal IReadOnlyList<Post>? Follow(string from, string to, string? paneId)
    {
        List<Post> changed = [];
        lock (_lock)
        {
            IReadOnlyList<Surfaces.SurfaceEvent>? unheard = Answers.IsDurable ? Answers.Read(from) : [];
            if (unheard is null) return null;
            var threads = unheard.Select(e => e.SurfaceId).ToHashSet(StringComparer.Ordinal);
            var asked = _posts.Where(p => p.From.ProcessId == to && p.State == Post.Open && p.Answer is null)
                .Select(p => p.AnswerThread).ToHashSet(StringComparer.Ordinal);
            // A round is replaced by its asker's key, which says nothing in its thread.
            var keys = _posts.Where(p => p.From.ProcessId == to && p.State == Post.Open && p.Answer is null && p.Round?.Key is not null)
                .Select(p => (p.Round!.Protocol, p.Round.Key)).ToHashSet();
            var now = Now;
            foreach (var p in _posts.Where(p => p.From.ProcessId == from && p.OfAgent))
            {
                var open = InboxRule.IsOpen(p);
                if (!open && !p.InQueue && !threads.Contains(p.AnswerThread)) continue;
                var moved = p with { From = p.From with { ProcessId = to, PaneId = paneId } };
                if (open && p.Asks && (asked.Contains(p.AnswerThread) || (p.Round?.Key is { } k && keys.Contains((p.Round.Protocol, k)))))
                    moved = moved with
                    {
                        State = Post.Withdrawn, ReadAt = p.ReadAt ?? now, Resolved = p.Resolved ?? new PostResolved("withdrawn", now), DismissedAt = now,
                    };
                changed.Add(moved);
            }
            // What another process asked again under its key: the agent that comes back to it is told so.
            changed.AddRange(_posts.Where(p => p.From.ProcessId != from && p.From.ProcessId != to && p.AskedBefore?.Contains(from) == true)
                .Select(p => p with { AskedBefore = [.. p.AskedBefore!.Select(b => b == from ? to : b).Distinct()] }));
            // Whoever posted it: what is about the terminal that ended is about the one its agent goes on in.
            var about = _posts.Where(p => p.IsAbout(from) && changed.All(c => c.Id != p.Id)).ToList();
            changed = [.. changed.Concat(about).Select(p => p.IsAbout(from) ? p.About(from, to, paneId) : p)];
            string[] except = [.. threads.Where(asked.Contains)];
            foreach (var thread in except)
                ServerLog.Log($"post store: an answer in {from}/{thread} is not given to {to}, which asks something else there now (its post keeps the answer)");
            if (!Answers.Follow(from, to, except, (db, tx) =>
                {
                    if (_persistent && _table == "posts") foreach (var p in changed) WriteRow(db, tx, p);
                })) return null;
            foreach (var p in changed) _posts[_posts.FindIndex(x => x.Id == p.Id)] = p;
        }
        if (_table == "notices") foreach (var p in changed) Persist(p);
        return changed;
    }

    /// <summary>Says a post has changed: one <see cref="SaveAnswer"/> recorded, or one whose terminal ended and which waits for its agent.</summary>
    internal void Announce(Post post) => Changed?.Invoke(post);

    /// <summary>
    /// Marks posts resolved (and read) with <paramref name="reason"/>: what each asked for no longer applies. One
    /// already resolved keeps its first reason. Returns the ones that changed.
    /// </summary>
    public IReadOnlyList<Post> Resolve(IReadOnlyCollection<string> ids, string reason)
    {
        List<Post> changed = [];
        if (ids.Count == 0) return changed;
        lock (_lock)
        {
            var now = Now;
            for (var i = 0; i < _posts.Count; i++)
            {
                var n = _posts[i];
                if (n.Resolved is not null || !ids.Contains(n.Id)) continue;
                _posts[i] = n with { Resolved = new PostResolved(reason, now, ActingOn), ReadAt = n.ReadAt ?? now };
                changed.Add(_posts[i]);
            }
        }
        foreach (var n in changed) { Persist(n); Changed?.Invoke(n); }
        return changed;
    }

    /// <summary>
    /// <paramref name="processId"/> has ended. What it asked that nothing is left to do about is resolved
    /// (<see cref="InboxRule.Fact.PosterGone"/>); of an agent that can be resumed only what a program of its own asked
    /// (<see cref="Post.OfAgent"/>), for the answer to the rest is kept. Nothing changed in the other posts that took a
    /// reply or a press, but what is true of them did (nobody hears one now, or only later), so the windows that show them are told.
    /// </summary>
    internal void PosterGone(string processId)
    {
        var kept = AwaitsResume(processId);
        var told = Resolve([.. OpenFrom(processId).Where(n => !(kept && n.OfAgent)
            && InboxRule.ForPost(n, InboxRule.Fact.PosterGone) == InboxRule.Verdict.Resolved).Select(n => n.Id)], InboxRule.PosterGoneReason)
            .Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var n in List(filter: n => n.From.ProcessId == processId && ShowsWhoHears(n) && !told.Contains(n.Id))) Announce(n);
    }

    /// <summary>The processes that posted something still open, or still answerable, that nobody hears an answer to.</summary>
    internal IReadOnlyList<string> GonePosters() =>
        [.. List(filter: n => n.InQueue && (InboxRule.IsOpen(n) || PostAsks.TakesAnswer(n) || ShowsWhoHears(n)))
            .Select(n => n.From.ProcessId).OfType<string>().Distinct().Where(pid => !IsLive(pid) && !AwaitsResume(pid))];

    /// <summary>The open post in a terminal's thread (an asking surface's id, or <c>notice:&lt;id&gt;</c>), if any.</summary>
    public Post? OpenIn(string processId, string thread) =>
        LastIn(processId, thread, n => n.State == Post.Open && n.Answer is null);

    /// <summary>The latest post of <paramref name="processId"/>'s in <paramref name="thread"/>, whatever became of it.</summary>
    internal Post? LastIn(string processId, string thread, Func<Post, bool>? where = null)
    {
        lock (_lock)
            return _posts.LastOrDefault(n => n.From.ProcessId == processId && n.AnswerThread == thread
                && where?.Invoke(n) != false);
    }

    /// <summary>
    /// Replaces an open post's surface content (the emitter redrew the question: a corrected title, an interview's
    /// "thinking…"), keeping everything else. Null when there is no such open post.
    /// </summary>
    public Post? Refresh(string id, string? title, PostSurface surface, PostTerminal? terminal = null)
    {
        Post updated;
        lock (_lock)
        {
            var at = _posts.FindIndex(n => n.Id == id);
            if (at < 0 || _posts[at].State != Post.Open) return null;
            var prior = _posts[at];
            if (prior.Title == title && prior.Surface is { } s && s.Placement == surface.Placement && s.Shows(surface)
                && prior.Terminal == terminal) return prior;
            updated = prior with { Title = title, Surface = surface, Terminal = terminal, UpdatedAt = Now };
            _posts[at] = updated;
        }
        Persist(updated);
        Changed?.Invoke(updated);
        return updated;
    }

    /// <summary>
    /// The posts a terminal posted that still ask something of the user (<see cref="InboxRule.IsOpen"/>), oldest
    /// first. Cheap enough for the input path: one pass under the lock, no copy when there are none.
    /// </summary>
    public IReadOnlyList<Post> OpenFrom(string processId)
    {
        lock (_lock)
        {
            List<Post>? found = null;
            foreach (var n in _posts)
                if (n.From.ProcessId == processId && InboxRule.IsOpen(n))
                    (found ??= []).Add(n);
            return found ?? (IReadOnlyList<Post>)[];
        }
    }

    private static bool Matches(Post n, IReadOnlyCollection<string>? ids, string? projectKey) =>
        ids is { Count: > 0 } ? ids.Contains(n.Id) : projectKey is not null && n.ProjectKey == projectKey;

    /// <summary>
    /// Newest first. <paramref name="filter"/> narrows further (the notice wrappers list posts that did not come
    /// from a surface; the archive wrappers list closed surface posts).
    /// </summary>
    public IReadOnlyList<Post> List(string? projectKey = null, bool unreadOnly = false, int limit = MaxPosts, Func<Post, bool>? filter = null)
    {
        lock (_lock)
            return _posts.Where(n => (projectKey is null || n.ProjectKey == projectKey) && (!unreadOnly || n.ReadAt is null)
                    && (filter?.Invoke(n) ?? true))
                .OrderByDescending(n => n.UpdatedAt).Take(Math.Clamp(limit, 1, MaxPosts)).ToList();
    }

    public Post? Get(string id)
    {
        lock (_lock) return _posts.FirstOrDefault(n => n.Id == id);
    }

    /// <summary>Whether a project has a post the user has not read, or one that comes back to them.</summary>
    public bool HasUnread(string projectKey)
    {
        lock (_lock) return _posts.Any(n => n.ProjectKey == projectKey && (n.ReadAt is null || Snoozed(n)));
    }

    /// <summary>The projects <see cref="HasUnread"/> is true of.</summary>
    public IReadOnlyList<string> UnreadProjects()
    {
        lock (_lock) return _posts.Where(n => n.ReadAt is null || Snoozed(n)).Select(n => n.ProjectKey).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// A project has another key now: its posts go along, those the user still has to see first, then the latest, and what they have
    /// dealt with only as far as there is room, because the move itself removes nothing. The rest stays under the old key. Of two
    /// posts under one <see cref="Post.Key"/>, the one that still waits, else the later, keeps it.
    /// </summary>
    public void MoveProject(string from, string to, string toName)
    {
        List<Post> changed = [];
        lock (_lock)
        {
            var room = _maxPerProject - _posts.Count(n => n.ProjectKey == to);
            foreach (var old in _posts.Where(n => n.ProjectKey == from).OrderByDescending(Kept).ThenByDescending(n => n.UpdatedAt).ToList())
            {
                if (room-- <= 0 && !Kept(old)) break;
                var moved = old with { ProjectKey = to, ProjectName = toName };
                if (old.Key is not null && _posts.Find(n => n.ProjectKey == to && n.Key == old.Key) is { } other)
                {
                    if ((Kept(old), old.UpdatedAt).CompareTo((Kept(other), other.UpdatedAt)) > 0) Set(other, other with { Key = null });
                    else moved = moved with { Key = null };
                }
                Set(old, moved);
            }
        }
        foreach (var n in changed) { Persist(n); Changed?.Invoke(n); }
        if (changed.Count > 0) ServerLog.Log($"post store: {changed.Count(n => n.ProjectKey == to)} posts of {from} moved to {to}");

        bool Kept(Post n) => n.ReadAt is null || Snoozed(n) || StillWaits(n) || ErrandWaits(n);
        void Set(Post was, Post now)
        {
            _posts[_posts.IndexOf(was)] = now;
            changed.RemoveAll(n => n.Id == now.Id);
            changed.Add(now);
        }
    }

    // ---- persistence ------------------------------------------------------------------------------

    private bool HasRoom(string what)
    {
        if (_disk is null || _disk.HasRoom(out var transition)) return true;
        if (transition is not null) ServerLog.Log($"post store: {transition}");
        ServerLog.Log($"post store: {what} kept in memory only: the disk is below its free-space floor");
        return false;
    }

    /// <summary>
    /// Writes a post as it stands NOW, not as the caller last saw it: two changes at once (a read mark and an answer)
    /// wrote in either order, and the older copy landing last took the answer off the disk.
    /// </summary>
    private void Persist(Post changed)
    {
        if (!_persistent) return;
        lock (_lock)
            if (_posts.FirstOrDefault(p => p.Id == changed.Id) is { } current) PersistLocked(current);
    }

    private void PersistLocked(Post n)
    {
        // Over the old notices.db (an import that failed), only what an older daemon reads as a live notice is
        // written there: a surface's question or a closed one would come back to it as a notice. The rest is
        // memory-only until the import succeeds.
        if (_table == "notices" && !(n.Surface is null && n.InQueue)) { DeleteRow(n.Id); return; }
        if (!HasRoom(n.Id)) return;
        try
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            WriteRow(db, tx, n);
            tx.Commit();
            if (_table == "posts") _posts[_posts.FindIndex(p => p.Id == n.Id)] = InFile(n);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"post store: {n.Id} not saved ({ex.GetType().Name}); kept in memory");
        }
    }

    /// <summary>Whether a notice's page is in <c>pages</c>, or goes there, and not in its row.</summary>
    private static bool KeepsPageApart(Post n) => n.Html is null ? n.SavedPage is not null : n.HtmlBytes > MaxPageInRow;

    /// <summary>The post without the text of the pages <see cref="WriteRow"/> has put in <c>pages</c>.</summary>
    private static Post InFile(Post n)
    {
        if (n.Html is not null && KeepsPageApart(n)) n = n with { Html = null, SavedPage = new SavedPage(n.HtmlHash!, n.HtmlBytes) };
        return n.Surface is { UnsavedPage: not null } s ? n with { Surface = s with { UnsavedPage = null } } : n;
    }

    private void WriteRow(SqliteConnection db, SqliteTransaction tx, Post n)
    {
        // A large notice page is kept once in `pages`, not rewritten into the row each time the notice is read or answered.
        var ownPage = _table == "posts" && KeepsPageApart(n);
        var pageHash = ownPage ? n.HtmlHash : n.Surface?.PageHash;
        if (_table == "posts" && pageHash is { } hash && (ownPage ? n.Html : n.Surface?.UnsavedPage) is { } page)
        {
            using var p = db.CreateCommand();
            p.Transaction = tx;
            p.CommandText = "INSERT OR IGNORE INTO pages(hash, body) VALUES($h, $b)";
            p.Parameters.AddWithValue("$h", hash);
            p.Parameters.AddWithValue("$b", page);
            p.ExecuteNonQuery();
        }
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = _table == "posts"
                ? "INSERT INTO posts(id, post_json, page_hash) VALUES ($i, $j, $h) ON CONFLICT(id) DO UPDATE SET post_json = excluded.post_json, page_hash = excluded.page_hash"
                : $"INSERT INTO {_table}(id, {_column}) VALUES ($i, $j) ON CONFLICT(id) DO UPDATE SET {_column} = excluded.{_column}";
            cmd.Parameters.AddWithValue("$i", n.Id);
            cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(ownPage ? n with { Html = null } : n, Json));
            if (_table == "posts") cmd.Parameters.AddWithValue("$h", (object?)pageHash ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        if (_table == "posts")
            Exec(db, "DELETE FROM pages WHERE hash NOT IN (SELECT page_hash FROM posts WHERE page_hash IS NOT NULL)", tx);
    }

    private void DeleteRow(string id)
    {
        if (!_persistent) return;
        try
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"DELETE FROM {_table} WHERE id = $i";
            cmd.Parameters.AddWithValue("$i", id);
            cmd.ExecuteNonQuery();
            if (_table == "posts") Exec(db, "DELETE FROM pages WHERE hash NOT IN (SELECT page_hash FROM posts WHERE page_hash IS NOT NULL)");
        }
        catch (Exception ex)
        {
            ServerLog.Log($"post store: removal of {id} not saved ({ex.GetType().Name})");
        }
    }

    /// <summary>
    /// The file an HTML post's page was written to on this host, so the window opens it in the viewer as it would
    /// any report an agent wrote; null when there is none (no HTML, memory mode, or a write that failed).
    /// </summary>
    public string? PagePathOf(Post n)
    {
        if (!n.HasHtml || _pagesDir is null) return null;
        var file = Path.Combine(_pagesDir, n.Id + ".html");
        return File.Exists(file) ? file : null;
    }

    private void WritePage(Post n)
    {
        if (_pagesDir is null || !_persistent) return;
        var file = Path.Combine(_pagesDir, n.Id + ".html");
        try
        {
            if (!n.HasHtml) { if (File.Exists(file)) File.Delete(file); return; }
            if (HtmlOf(n) is not { } html) return;
            Directory.CreateDirectory(_pagesDir);
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, html, new UTF8Encoding(false));
            SharedFile.Replace(tmp, file);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"post store: page of {n.Id} not written ({ex.GetType().Name}); the window shows it inline");
        }
    }

    private string? ReadPage(string id)
    {
        if (_pagesDir is null) return null;
        var file = Path.Combine(_pagesDir, id + ".html");
        try { return File.Exists(file) ? File.ReadAllText(file, Encoding.UTF8) : null; }
        catch (Exception ex)
        {
            ServerLog.Log($"post store: page of {id} not read ({ex.GetType().Name})");
            return null;
        }
    }

    private void DeletePage(string id)
    {
        if (_pagesDir is null) return;
        try { File.Delete(Path.Combine(_pagesDir, id + ".html")); }
        catch (Exception ex) { ServerLog.Log($"post store: page of {id} not removed ({ex.GetType().Name})"); }
    }

    // ---- wire -------------------------------------------------------------------------------------

    /// <summary>
    /// What a client is told about a post: every field a notice always had (an older window reads a post as the
    /// notice it is), plus the parts a post may carry — its surface, question, answer, state and thread.
    /// </summary>
    internal object Wire(Post n, bool withHtml = true, bool withData = true) => new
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
        html = withHtml ? HtmlOf(n) : null,
        hasHtml = n.HasHtml,
        // Which page it is, for a window that fetches it in parts and keeps it while it is the same.
        page = n.HtmlHash is { } hash ? new { hash, bytes = n.HtmlBytes } : null,
        htmlPath = PagePathOf(n),
        actions = n.Actions.Where(a => Offers(n, a)).Select(a => new { id = a.Id, label = a.Label, effect = a.Effect }).ToArray(),
        from = new { processId = n.From.ProcessId, name = n.From.Name, agent = n.From.Agent, paneId = n.From.PaneId, owner = n.From.Owner?.Name },
        // The terminal it is about, when its poster named one: "Go to terminal" goes there.
        terminal = n.Terminal?.Wire(),
        createdAt = n.CreatedAt,
        updatedAt = n.UpdatedAt,
        // Changes only when it is posted (again): a client drops what was written for the one before.
        postedAt = n.PostedAt ?? n.CreatedAt,
        readAt = n.ReadAt,
        pressed = n.Pressed is { } p ? new { actionId = p.ActionId, at = p.At, said = p.Said } : null,
        resolved = n.Resolved is { } r ? new { reason = r.Reason, at = r.At, on = r.On } : null,
        routing = n.Routing,
        scope = n.Scope ?? "project",
        demand = n.Demand,
        state = n.State,
        dismissedAt = n.DismissedAt,
        dismissedOn = n.DismissedOn,
        thread = n.AnswerThread,
        question = n.Ask is { } q ? PostAsks.QuestionWire(q) : null,
        // A Program Question / Edit round (docs/protocols): its questions or file, claimed app, expiry, state.
        round = n.Round is not null ? ProgramQuestion.RoundState.WindowWire(n) : null,
        // The backlog item it was asked for: whoever shows the item finds its open question by it.
        itemId = n.Work?.ItemId,
        // Where the poster hears the answer (surface.waitEvent's surfaceId), for a post that asks.
        answerSurfaceId = n.Asks ? n.AnswerThread : null,
        answer = n.Answer is { } a ? PostAsks.AnswerWire(n, a) : null,
        surface = n.Surface is { } s ? new
        {
            id = s.Id, kind = s.Kind, placement = s.Placement,
            data = !withData ? (JsonElement?)null : withHtml ? DataWithPage(s) : s.Data,
            hasPage = s.HasPageToRead,
            page = s is { PageHash: { } h, PageBytes: { } size } ? new { hash = h, bytes = size } : null,
            actions = s.Actions,
        } : null,
        // The daemon's verdict: the window offers a reply box on this post.
        replyable = IsReplyable(n),
        // And whether it takes an answer at all now (a question still open, or a replyable post).
        answerable = TakesAnswer(n),
        // How it waits on the user: "new", "seen" (read, not answered) or "none". What its terminal's marks are drawn from.
        waits = Waits(n),
        // Whether it is off the user's lists: read, for one that only informs; answered or put away, for one that asks.
        cleared = Cleared(n),
        // Whether it is counted and listed as "Needs you", on every client.
        needsYou = NeedsYou(n),
        // Until when the user put it off, while they have; and whether they may.
        snoozedUntil = SnoozedUntil(n),
        snoozable = Snoozable(n),
        // Something to do at a place outside BeagleTerm: it stands above everything until it is done. `watched`: the place says when.
        errand = n.Errand is { } e ? new { url = e.Url, state = e.State, until = e.Until, watched = e.Tells, said = e.Said } : null,
        // Its agent has ended and can be resumed: an answer is kept for it, and nobody hears it until then.
        awaitsResume = n.From.ProcessId is { } poster && TakesAnswer(n) && AwaitsResume(poster) ? true : (bool?)null,
        // The same, and an answer given now goes on to its backlog item, or to a new one in its project.
        handsOn = TakesAnswer(n) && HandsOn(n) ? true : (bool?)null,
        // The backlog item that carries its answer on.
        handed = n.Handed is { } h2 ? new { itemId = h2.ItemId, title = h2.Title, at = h2.At } : null,
        // It was answered, and nobody has taken the answer yet.
        untaken = Untaken(n) ? true : (bool?)null,
        cwd = n.Cwd,
        repo = n.Repo,
    };
}
