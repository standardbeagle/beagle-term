using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Projects;

/// <summary>One working tree (or, for a folder project, the folder) of a project on this host.</summary>
internal sealed record ProjectCheckout(
    string Root,
    string? MainRoot,
    string? Branch,
    bool Detached,
    bool IsLinkedWorktree,
    DateTime LastActive);

/// <summary>
/// A project this host's daemon has seen (<see cref="ProjectRegistry"/>). <see cref="Kind"/> is
/// <c>git</c> or <c>folder</c>. The key is this daemon's own spelling — <c>origin:&lt;url&gt;</c>,
/// <c>repo:&lt;mainRoot&gt;</c> or <c>folder:&lt;path&gt;</c> — and the window qualifies the last two
/// with the host it reached the daemon through, because only it knows that name. An origin key is
/// the same on every host, which is what merges one repository's checkouts across hosts; a folder
/// never merges (it is single-system).
/// </summary>
internal sealed record ProjectEntry(
    string Key,
    string Kind,
    string Name,
    string? OriginUrl,
    string? MainRoot,
    string? Folder,
    IReadOnlyList<ProjectCheckout> Checkouts,
    DateTime FirstSeen,
    DateTime LastActive,
    bool Pinned);

/// <summary>
/// The daemon's record of the projects seen on its host (docs/design/left-rail/SPEC.md §6.4): every
/// git repository a terminal, shell or agent worked in, and every non-git folder a terminal was
/// opened in. It is what the Projects lens shows under "Recent" once nothing is open in a project,
/// and what a pin is a flag on. Each host keeps its own (its projects are its paths); the window
/// merges hosts.
///
/// <para>
/// Recording. A git project is recorded from every identity the daemon reads (a launch, a shell's
/// cwd after a command, a window's <c>project.identify</c>), so a repository a shell merely visited
/// is history too. A folder is recorded only where something was OPENED — a spawn's cwd or a
/// window's identify of a launch path — never from a shell's every <c>cd</c>; and never the home
/// directory or a filesystem root, where every terminal starts and which are not a project.
/// <see cref="LastActive"/> is written at most once per <see cref="TouchInterval"/> per project.
/// </para>
/// <para>
/// Bounds. <see cref="MaxProjects"/> entries and <see cref="MaxCheckouts"/> checkouts per project.
/// What leaves by itself is <see cref="ProjectOffer"/>'s to say (<see cref="Review"/>, reason <c>retired</c>): a project of
/// temporary or missing folders only, some time after its last use. Over the cap the least recently active unpinned entry that
/// <see cref="Keep"/> does not hold (one with unread notices) goes, logged and announced
/// (<see cref="Removed"/> with reason <c>over-cap</c>). <see cref="Forget"/> is the user's removal.
/// </para>
/// <para>
/// Persisted in <c>projects.db</c> beside <c>desktops.db</c> (SQLite, WAL, unpooled, one connection
/// per write), loaded whole at start. A database that cannot be opened is left on disk untouched and
/// the registry runs in memory for this daemon's life; a write that fails is logged and the entry is
/// kept in memory.
/// </para>
/// </summary>
internal sealed class ProjectRegistry
{
    internal const int MaxProjects = 500;
    internal const int MaxCheckouts = 32;
    internal static readonly TimeSpan TouchInterval = TimeSpan.FromSeconds(60);
    internal const int SchemaVersion = 1;

    internal const string KindGit = "git";
    internal const string KindFolder = "folder";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _lock = new();
    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly int _maxProjects;
    private readonly string? _home;
    private readonly Dictionary<string, ProjectEntry> _entries = new(StringComparer.Ordinal);
    /// <summary>When each entry's LastActive was last persisted/announced.</summary>
    private readonly Dictionary<string, DateTime> _touched = new(StringComparer.Ordinal);
    private bool _persistent;
    /// <summary>The projects lists leave out, as of the last <see cref="Review"/> or <see cref="Record"/>.</summary>
    private readonly HashSet<string> _notOffered = new(StringComparer.Ordinal);
    private readonly DateTime _startedAt;

    /// <summary>The rule for what is worth offering and what leaves; null (tests of other things) offers and keeps everything.</summary>
    internal ProjectOffer? Offer { get; }

    /// <summary>Nothing is removed this soon after the start: terminals may still be on their way from the daemon before.</summary>
    internal static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(10);

    /// <summary>Raised (outside the lock) with an entry that was added or changed.</summary>
    internal Action<ProjectEntry>? Changed { get; set; }

    /// <summary>Raised (outside the lock) with a removed key and why: <c>forgotten</c>, <c>retired</c> or <c>over-cap</c>.</summary>
    internal Action<string, string>? Removed { get; set; }

    /// <summary>An entry the cap must not evict besides pinned ones (one with unread notices).</summary>
    internal Func<string, bool>? Keep { get; set; }

    /// <param name="path">The database; null keeps the registry in memory (tests).</param>
    /// <param name="home">The home directory, never recorded as a folder project; null reads the user's.</param>
    public ProjectRegistry(string? path, TimeProvider? time = null, int maxProjects = MaxProjects, string? home = null,
        ProjectOffer? offer = null)
    {
        Offer = offer;
        _path = path;
        _time = time ?? TimeProvider.System;
        _startedAt = _time.GetUtcNow().UtcDateTime;
        _maxProjects = Math.Max(1, maxProjects);
        _home = NormalizeFolder(home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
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
                    throw new InvalidOperationException($"projects.db is schema {version}; this daemon reads {SchemaVersion}");
            }
            Exec(db, "CREATE TABLE IF NOT EXISTS projects(key TEXT PRIMARY KEY, entry_json TEXT NOT NULL)");
            Exec(db, $"PRAGMA user_version = {SchemaVersion}");
            using var read = db.CreateCommand();
            read.CommandText = "SELECT entry_json FROM projects";
            using var r = read.ExecuteReader();
            while (r.Read())
            {
                ProjectEntry? e;
                try { e = JsonSerializer.Deserialize<ProjectEntry>(r.GetString(0), Json); }
                catch (JsonException) { e = null; }
                if (e is null || string.IsNullOrEmpty(e.Key)) continue;
                _entries[e.Key] = e with { Checkouts = e.Checkouts ?? [] };
                _touched[e.Key] = e.LastActive;
            }
            // Until the first review has looked at the disk, the paths decide.
            if (offer is not null)
            {
                var old = offer.Superseded([.. _entries.Values]);
                foreach (var e in _entries.Values)
                    if (!ProjectOffer.Judge(e, offer.Places.ByPath, superseded: old.ContainsKey(e.Key)).Offered) _notOffered.Add(e.Key);
            }
            _persistent = true;
        }
        catch (Exception ex)
        {
            _entries.Clear();
            _touched.Clear();
            _notOffered.Clear();
            ServerLog.Log($"project registry: {path} could not be opened ({ex.GetType().Name}: {ex.Message}); " +
                "keeping projects in memory for this daemon's life, the file is left as it is");
        }
    }

    /// <summary>Opens the database file beside it in the same directory (the notices use it too).</summary>
    internal string? DatabasePath => _persistent ? _path : null;

    public bool IsPersistent { get { lock (_lock) return _persistent; } }

    public int Count { get { lock (_lock) return _entries.Count; } }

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

    // ---- keys -------------------------------------------------------------------------------------

    /// <summary>A folder path as it is keyed: canonical for the host, without a trailing separator.</summary>
    internal static string? NormalizeFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return RepoPaths.Canonicalize(path.Trim());
    }

    /// <summary>
    /// This daemon's key for what <paramref name="identity"/> says about <paramref name="path"/>: the
    /// origin when there is one, else the main working tree, else (no repository) the folder. Null for
    /// a read that failed, or a folder with no path.
    /// </summary>
    internal static string? KeyOf(RepoIdentity identity, string? path)
    {
        if (identity.State == RepoIdentityStates.Repo) return identity.ProjectKey;
        if (identity.State == RepoIdentityStates.None && NormalizeFolder(path) is { } folder) return "folder:" + folder;
        return null;
    }

    /// <summary>A project's display name: the repository's last path segment, else its folder's name.</summary>
    internal static string NameOf(RepoIdentity identity, string? folder)
    {
        if (!string.IsNullOrEmpty(identity.OriginUrl))
        {
            var segs = identity.OriginUrl.Split('/', ':').Where(s => s.Length > 0).ToArray();
            if (segs.Length > 0)
            {
                var last = segs[^1];
                return last.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? last[..^4] : last;
            }
        }
        return Basename(identity.MainRoot ?? identity.Root ?? folder ?? "");
    }

    private static string Basename(string path)
    {
        var parts = path.Split('/', '\\').Where(s => s.Length > 0).ToArray();
        return parts.Length > 0 ? parts[^1] : path;
    }

    private bool IsFolderWorthRecording(string folder)
    {
        if (_home is not null && string.Equals(folder, _home, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return false;
        // A filesystem root ("/", "C:\", "C:") is where nothing in particular is.
        var trimmed = folder.TrimEnd('/', '\\');
        return trimmed.Length > 0 && !(trimmed.Length == 2 && trimmed[1] == ':');
    }

    // ---- writes -----------------------------------------------------------------------------------

    /// <summary>
    /// Records that something on this host works in <paramref name="path"/>, which
    /// <paramref name="identity"/> says is in that project. A folder (no repository) is recorded only
    /// when <paramref name="opened"/> — something was opened there, not merely visited — and so is a checkout in a temp
    /// directory: tests and tools make and visit those by the hundred. A temp directory itself is never a project. Returns
    /// the entry's key, or null when there is none.
    /// </summary>
    public string? Record(string? path, RepoIdentity identity, bool opened)
    {
        var key = KeyOf(identity, path);
        if (key is null) return null;
        var isFolder = identity.State != RepoIdentityStates.Repo;
        var folder = isFolder ? NormalizeFolder(path) : null;
        if (isFolder && (!opened || folder is null || !IsFolderWorthRecording(folder))) return null;

        var now = _time.GetUtcNow().UtcDateTime;
        var root = isFolder ? folder! : identity.Root ?? identity.MainRoot ?? NormalizeFolder(path) ?? "";
        if (Offer?.Places is { } places)
        {
            if (places.IsTempRoot(root)) return null;
            if (!opened && places.ByPath(root) == FolderPlace.Temporary)
                lock (_lock) if (!_entries.TryGetValue(key, out var known) || known.Checkouts.All(c => c.Root != root)) return known?.Key;
        }
        // An agent's own work folder: opening a terminal there does not offer it.
        var agentsOwn = Offer?.Places.ByPath(root) == FolderPlace.AgentWork;
        ProjectEntry? changed = null;
        var full = false;
        lock (_lock)
        {
            if (opened) _used[key] = now;
            _entries.TryGetValue(key, out var prior);
            var checkout = new ProjectCheckout(root, isFolder ? null : identity.MainRoot, isFolder ? null : identity.Branch,
                !isFolder && identity.Detached, !isFolder && identity.IsLinkedWorktree, now);
            if (prior is null)
            {
                var entry = new ProjectEntry(key, isFolder ? KindFolder : KindGit, NameOf(identity, folder),
                    isFolder ? null : identity.OriginUrl, isFolder ? null : identity.MainRoot ?? identity.Root, folder,
                    [checkout], now, now, Pinned: false);
                _entries[key] = entry;
                if ((!opened || agentsOwn) && Offer is not null && !ProjectOffer.Judge(entry, Offer.Places.ByPath).Offered) _notOffered.Add(key);
                full = _entries.Count > _maxProjects;
                changed = entry;
            }
            else
            {
                var checkouts = prior.Checkouts.ToList();
                // The same checkout under a link's name, as it was recorded before links were followed.
                var renamed = checkouts.RemoveAll(c => c.Root != root && Offer?.Places.RealOf(c.Root) == root) > 0;
                var at = checkouts.FindIndex(c => c.Root == root);
                var material = at < 0;
                if (at >= 0)
                {
                    var old = checkouts[at];
                    material = old.Branch != checkout.Branch || old.Detached != checkout.Detached
                        || old.IsLinkedWorktree != checkout.IsLinkedWorktree || old.MainRoot != checkout.MainRoot;
                    material |= renamed;
                    checkouts[at] = checkout;
                }
                else
                {
                    checkouts.Add(checkout);
                    if (checkouts.Count > MaxCheckouts)
                    {
                        var oldest = checkouts.Where(c => c.Root != root).MinBy(c => c.LastActive)!;
                        checkouts.Remove(oldest);
                        ServerLog.Log($"project registry: {key} has over {MaxCheckouts} checkouts; dropped {oldest.Root}");
                    }
                }
                var due = !_touched.TryGetValue(key, out var last) || now - last >= TouchInterval;
                // What something was just opened in is worth offering; the next review says for how long.
                var back = opened && !agentsOwn && _notOffered.Remove(key);
                if (!material && !due && !back) return key;
                var entry = prior with { Checkouts = checkouts, LastActive = now };
                _entries[key] = entry;
                changed = entry;
            }
            _touched[key] = now;
        }
        Save(key);
        if (full) EvictOverCap(key);
        // Another project may have taken the room before this was said: a removed one is not announced.
        if (Get(key) is not null) Changed?.Invoke(changed!);
        return key;
    }

    /// <summary>
    /// The entry, when work is about to be filed under it (a backlog item, a notice), or null when it is gone. For
    /// <see cref="SettleTime"/> after this it stays, so a review or the cap that looked before the work was there does not
    /// remove it from under that work.
    /// </summary>
    public ProjectEntry? Use(string key)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var entry)) return null;
            _used[key] = _time.GetUtcNow().UtcDateTime;
            return entry;
        }
    }

    /// <summary>When each project was last opened or had work filed under it; entries older than <see cref="SettleTime"/> say nothing.</summary>
    private readonly Dictionary<string, DateTime> _used = [];

    /// <summary><see cref="Use"/> for the project around a folder, if there is one.</summary>
    public void UseAt(string? folder)
    {
        if (folder is not null && Offer?.ProjectAround(List(), folder) is { } key) Use(key);
    }

    /// <summary>
    /// Used after <paramref name="looked"/> (when what holds the projects was read), or so shortly before that the work may
    /// not have been there yet. Counted from the look, not from now: a computer can sleep in between.
    /// </summary>
    private bool UsedSinceLocked(string key, DateTime looked) => _used.TryGetValue(key, out var at) && looked - at < SettleTime;

    /// <summary>Sets an entry's pin. Null when there is no such entry.</summary>
    public ProjectEntry? SetPinned(string key, bool pinned)
    {
        ProjectEntry entry;
        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var prior)) return null;
            if (prior.Pinned == pinned) return prior;
            entry = prior with { Pinned = pinned };
            _entries[key] = entry;
            if (pinned) _notOffered.Remove(key);
        }
        Save(key);
        Changed?.Invoke(entry);
        return entry;
    }

    /// <summary>The user's removal. False when there was no such entry.</summary>
    public bool Forget(string key)
    {
        lock (_lock)
        {
            if (!_entries.Remove(key)) return false;
            _touched.Remove(key);
            _notOffered.Remove(key);
        }
        Save(key);
        ServerLog.Log($"project registry: {key} forgotten");
        Removed?.Invoke(key, "forgotten");
        return true;
    }

    /// <summary>
    /// Looks at every project's folders and at what holds each, says which are worth offering, and removes the ones whose time
    /// is up (<see cref="ProjectOffer"/>). Reads the disk, so it runs in the background, one at a time.
    /// </summary>
    public void Review()
    {
        if (Offer is null) return;
        lock (_reviewing)
        {
            var look = Offer.Places.Now();
            var entries = List();
            foreach (var root in entries.SelectMany(ProjectOffer.RootsOf)) look.Of(root);
            var now = _time.GetUtcNow().UtcDateTime;
            var held = Offer.HeldNow(entries, look.Of);
            var mayRemove = held.Complete && now - _startedAt >= SettleTime;
            // A store that can't be read may keep something under the old key: then it stays listed.
            IReadOnlyDictionary<string, string> old = held.Complete ? Offer.Superseded(entries, look.Of) : new Dictionary<string, string>();
            var moves = old.Where(m => entries.First(e => e.Key == m.Key) is var e && Offer.MayMove(e, look.Of, now)).ToList();
            if (moves.Count > 0)
            {
                foreach (var (from, to) in moves) MoveTo(from, to);
                entries = List();
                held = Offer.HeldNow(entries, look.Of);
                if (!held.Complete) (old, mayRemove) = (new Dictionary<string, string>(), false);
            }
            var gone = entries.SelectMany(ProjectOffer.RootsOf).Where(r => look.Of(r) == FolderPlace.Missing).ToHashSet(StringComparer.Ordinal);
            lock (_lock) _gone = gone;
            List<ProjectEntry> changed = [];
            List<string> retired = [];
            foreach (var e in entries)
            {
                var standing = ProjectOffer.Judge(e, look.Of, held.Filed.Contains(e.Key), held.Running.Contains(e.Key), old.ContainsKey(e.Key));
                var due = mayRemove && standing.RetireAfter is { } after && now - e.LastActive >= after && Keep?.Invoke(e.Key) != true;
                lock (_lock)
                {
                    // Used, pinned or removed while this looked: the next review has the news.
                    if (!_entries.TryGetValue(e.Key, out var current) || !ReferenceEquals(current, e)) continue;
                    if (due && UsedSinceLocked(e.Key, now)) due = false;
                    if (due)
                    {
                        _entries.Remove(e.Key);
                        _touched.Remove(e.Key);
                        _notOffered.Remove(e.Key);
                        retired.Add(e.Key);
                    }
                    else if (standing.Offered ? _notOffered.Remove(e.Key) : _notOffered.Add(e.Key)) changed.Add(e);
                }
                if (!due) continue;
                Save(e.Key);
                ServerLog.Log($"project registry: {e.Key} retired ({standing.Why}; last active {e.LastActive:o})");
            }
            foreach (var key in retired)
            {
                Removed?.Invoke(key, "retired");
                // Opened again before this was said: a window that heard that first would now drop a project that is there.
                if (Get(key) is { } back) Changed?.Invoke(back);
            }
            foreach (var e in changed) if (Get(e.Key) is { } current) Changed?.Invoke(current);
            lock (_lock) foreach (var key in _used.Keys.Where(k => !UsedSinceLocked(k, now)).ToList()) _used.Remove(key);
            Volatile.Write(ref _reviewedAt, now.Ticks);
        }
    }

    /// <summary>A project has another key now: what is filed under the old one, and its pin, go to the new one. Its old entry stays.</summary>
    private void MoveTo(string from, string to)
    {
        if (Get(to) is not { } now) return;
        Offer!.Move(new ProjectMove(from, to, now.Name));
        if (Get(from) is not { Pinned: true }) return;
        SetPinned(to, true);
        SetPinned(from, false);
        ServerLog.Log($"project registry: the pin of {from} moved to {to}");
    }

    /// <summary>The folders that were gone at the last review.</summary>
    private IReadOnlySet<string> _gone = new HashSet<string>();
    private readonly object _reviewing = new();
    private long _reviewedAt;
    private Task _review = Task.CompletedTask;

    /// <summary>Starts a review unless one runs or the last is younger than <see cref="ReviewInterval"/>; the task ends with it.</summary>
    public Task ReviewIfDue()
    {
        if (Offer is null) return Task.CompletedTask;
        lock (_lock)
        {
            if (!_review.IsCompleted) return _review;
            if (_time.GetUtcNow().UtcDateTime.Ticks - Volatile.Read(ref _reviewedAt) < ReviewInterval.Ticks) return Task.CompletedTask;
            return _review = Task.Run(() =>
            {
                try { Review(); }
                catch (Exception ex) { ServerLog.Log($"project registry: review failed ({ex.GetType().Name}: {ex.Message})"); }
            });
        }
    }

    internal static readonly TimeSpan ReviewInterval = TimeSpan.FromSeconds(60);

    /// <summary>Removes the projects used longest ago until the cap holds; none when what holds them can't be told.</summary>
    private void EvictOverCap(string adding)
    {
        // Asked outside the lock: what it reads has locks of its own. What is used after this is kept by UsedSinceLocked.
        var looked = _time.GetUtcNow().UtcDateTime;
        var held = Offer?.HeldNow(List());
        if (held is { Complete: false })
        {
            ServerLog.Log($"project registry: over {_maxProjects} projects; none removed, because what still needs them can't be read");
            return;
        }
        List<ProjectEntry> removed = [];
        lock (_lock)
        {
            while (_entries.Count > _maxProjects)
            {
                var victim = _entries.Values
                    .Where(e => e.Key != adding && !e.Pinned && !UsedSinceLocked(e.Key, looked) && Keep?.Invoke(e.Key) != true
                        && held?.Holds(e.Key) != true)
                    .MinBy(e => e.LastActive);
                if (victim is null) break;
                _entries.Remove(victim.Key);
                _touched.Remove(victim.Key);
                _notOffered.Remove(victim.Key);
                removed.Add(victim);
            }
        }
        foreach (var victim in removed)
        {
            Save(victim.Key);
            ServerLog.Log($"project registry: over {_maxProjects} projects; removed {victim.Key} (last active {victim.LastActive:o})");
            Removed?.Invoke(victim.Key, "over-cap");
            if (Get(victim.Key) is { } back) Changed?.Invoke(back);
        }
    }

    /// <summary>
    /// Writes <paramref name="key"/> as it stands: of two changes at once, the one made first may be saved last, and must not
    /// undo the other (a pin that brought back a project just forgotten).
    /// </summary>
    private void Save(string key)
    {
        if (!_persistent) return;
#if STATEWALK_SEAMS
        StatewalkSeams.At("registry.saving");
#endif
        lock (_lock)
        {
            var entry = _entries.GetValueOrDefault(key);
            try
            {
                using var db = Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = entry is null ? "DELETE FROM projects WHERE key = $k"
                    : "INSERT INTO projects(key, entry_json) VALUES ($k, $j) ON CONFLICT(key) DO UPDATE SET entry_json = excluded.entry_json";
                cmd.Parameters.AddWithValue("$k", key);
                if (entry is not null) cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(entry, Json));
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                ServerLog.Log($"project registry: {(entry is null ? "removal of " : "")}{key} not saved ({ex.GetType().Name}){(entry is null ? "" : "; kept in memory")}");
            }
        }
    }

    // ---- reads ------------------------------------------------------------------------------------

    /// <summary>Every entry, most recently active first.</summary>
    public IReadOnlyList<ProjectEntry> List()
    {
        lock (_lock) return _entries.Values.OrderByDescending(e => e.LastActive).ToList();
    }

    /// <summary>The entries worth listing (<see cref="ProjectOffer"/>), most recently active first.</summary>
    public IReadOnlyList<ProjectEntry> ListOffered()
    {
        lock (_lock) return _entries.Values.Where(e => !_notOffered.Contains(e.Key)).OrderByDescending(e => e.LastActive).ToList();
    }

    /// <summary>Whether lists show this project.</summary>
    public bool IsOffered(string key)
    {
        lock (_lock) return !_notOffered.Contains(key);
    }

    public ProjectEntry? Get(string key)
    {
        lock (_lock) return _entries.GetValueOrDefault(key);
    }

    /// <summary>
    /// The entry a typed reference names: an exact key, else a case-insensitive name (ambiguous when
    /// two entries share it), else a checkout root or folder that contains the path. For a superseded entry
    /// (<see cref="ProjectOffer.Superseded"/>) a path, and its name once lists leave it out, mean the entry that took its
    /// place. Null when none. What a folder is by its remote now, <see cref="FindNow"/> says.
    /// </summary>
    public (ProjectEntry? Entry, IReadOnlyList<ProjectEntry> Ambiguous) Find(string reference)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(reference, out var exact)) return (exact, []);
            var old = Offer is { } offer ? offer.Superseded([.. _entries.Values], f => _gone.Contains(f) ? FolderPlace.Missing : offer.Places.ByPath(f)) : null;
            ProjectEntry Now(ProjectEntry e) => old is not null && old.TryGetValue(e.Key, out var to) ? _entries[to] : e;
            // One that is still listed, for what is filed under it, is as much meant by the name as its successor.
            var named = _entries.Values.Where(e => string.Equals(e.Name, reference, StringComparison.OrdinalIgnoreCase))
                .Select(e => _notOffered.Contains(e.Key) ? Now(e) : e).DistinctBy(e => e.Key).ToList();
            if (named.Count == 1) return (named[0], []);
            if (named.Count > 1) return (null, named);
            if (NormalizeFolder(reference) is { } p && ProjectOffer.Deepest(_entries.Values, p, Within) is { } around) return (Now(around), []);
            return (null, []);
        }
    }

    /// <summary>
    /// <see cref="Find"/>, but a folder that is there means the project its repository is now, whatever it was recorded under before.
    /// One not recorded yet is recorded by <paramref name="open"/>; without that nothing is, and the registry answers.
    /// </summary>
    /// <param name="identify">Reads the disk.</param>
    public (ProjectEntry? Entry, IReadOnlyList<ProjectEntry> Ambiguous) FindNow(string reference, Func<string, RepoIdentity> identify,
        Action<string, RepoIdentity>? open = null)
    {
        if (Get(reference) is null && Path.IsPathFullyQualified(reference) && Directory.Exists(reference)
            && identify(reference) is { State: RepoIdentityStates.Repo } repo && KeyOf(repo, reference) is { } key)
        {
            if (Get(key) is null || Find(reference).Entry?.Key != key) open?.Invoke(reference, repo);
            if (Get(key) is { } entry) return (entry, []);
        }
        return Find(reference);
    }

    internal static bool Within(string path, string root)
    {
        if (path == root) return true;
        var sep = root.Contains('\\') && !root.Contains('/') ? '\\' : '/';
        return path.StartsWith(root.EndsWith(sep) ? root : root + sep, StringComparison.Ordinal);
    }

    /// <summary>
    /// Where a terminal opened "in" a project starts: its most recently active checkout, else its folder, else its main
    /// working tree — the first that still exists on this host. Null for none (or no entry).
    /// </summary>
    internal static string? RootOf(ProjectEntry? e)
    {
        if (e is null) return null;
        // A thread's own copy is never where new work starts: it holds that thread's commits (docs/design/chat-threads.md §3.6).
        var candidates = e.Checkouts.Where(c => !(c.IsLinkedWorktree && Backlog.GitBacklogWorktrees.IsThreadBranch(c.Branch)))
            .OrderByDescending(c => c.LastActive).Select(c => c.Root)
            .Append(e.Folder).Append(e.MainRoot);
        foreach (var root in candidates)
            if (!string.IsNullOrEmpty(root) && Path.IsPathRooted(root) && Directory.Exists(root)) return root;
        return null;
    }

    /// <summary>
    /// Where the backlog works for a project: <see cref="RootOf"/>, but the main working tree where that is a linked worktree.
    /// Whoever made the worktree may remove its folder at any time, and with it what the backlog had put beside it. A
    /// bare repository has no main working tree, so there the worktree stays.
    /// </summary>
    internal static string? MainCheckoutOf(ProjectEntry? e)
    {
        var root = RootOf(e);
        return e?.Checkouts.FirstOrDefault(c => c.Root == root) is { IsLinkedWorktree: true, MainRoot: { } main }
            && Path.IsPathRooted(main) && Path.Exists(Path.Combine(main, ".git")) ? main : root;
    }

    /// <summary>What a window is told about an entry.</summary>
    internal object Wire(ProjectEntry e) => new
    {
        key = e.Key,
        kind = e.Kind,
        name = e.Name,
        originUrl = e.OriginUrl,
        mainRoot = e.MainRoot,
        folder = e.Folder,
        checkouts = e.Checkouts.Select(c => new
        {
            root = c.Root, mainRoot = c.MainRoot, branch = c.Branch, detached = c.Detached,
            isLinkedWorktree = c.IsLinkedWorktree, lastActive = c.LastActive,
        }).ToArray(),
        firstSeen = e.FirstSeen,
        lastActive = e.LastActive,
        pinned = e.Pinned,
        offered = IsOffered(e.Key),
    };
}
