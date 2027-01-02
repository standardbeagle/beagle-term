using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The backlog's persistence: <c>backlog.db</c> beside <c>desktops.db</c> and <c>projects.db</c> in the daemon's data
/// directory (SQLite, WAL, unpooled, one connection per write), loaded whole at start, written through on every
/// change. The items and the pause switches survive a daemon restart and an upgrade; a schema newer than this build
/// reads is left on disk untouched, and opened again on the service's ticks.
///
/// <para>
/// Two kinds of change. What a user or a claim asks for goes through <see cref="Commit"/>: it is saved, or it is not made and
/// the caller says why (<see cref="SaveError"/>). What has already happened (a terminal ended, a lease was renewed) goes through
/// <see cref="Put"/>: refusing it would not undo it, so it stays in memory and is written when saving works again
/// (<see cref="Flush"/>, on every tick).
/// </para>
///
/// <para>
/// An item is one JSON column, so a later field is an additive change that needs no migration: an older build reading
/// a newer row ignores what it does not know. <c>user_version</c> moves only for a change an older build must not read.
/// </para>
/// </summary>
internal sealed class BacklogStore
{
    internal const int SchemaVersion = 1;
    /// <summary>Measured runs kept for the plan: enough for every project's usual time, and old ones say little about new work.</summary>
    internal const int MaxRuns = 500;
    /// <summary>Chat threads whose rest is kept: a row nobody comes back for goes when this many newer ones are there. One dropped too early only starts its grace again.</summary>
    internal const int MaxThreadSlots = 500;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>For a merge patch, in which a field left out would stay as it was.</summary>
    private static readonly JsonSerializerOptions WithNulls = new(Json) { DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    private readonly string? _path;
    private readonly object _lock = new();
    private Dictionary<string, BacklogItem> _items = new(StringComparer.Ordinal);
    private Dictionary<string, BacklogSourceConfig> _sources = new(StringComparer.Ordinal);
    /// <summary>Oldest first, at most <see cref="MaxRuns"/>.</summary>
    private List<BacklogRun> _runs = [];
    /// <summary>The running items whose agent rests, by item id: what the last look at the agents saw.</summary>
    private Dictionary<string, RestingAgent> _slots = new(StringComparer.Ordinal);
    /// <summary>The chat threads whose agent rests, by process id, also of terminals that are not here (yet).</summary>
    private Dictionary<string, RestingThread> _threadSlots = new(StringComparer.Ordinal);
    private BacklogPause _pause = BacklogPause.None;
    private bool _persistent;
    /// <summary>There was a file at some time: when it is missing later, that says nothing about what was in it.</summary>
    private bool _hadFile;
    /// <summary>The file is, or may already be, another daemon's: what is recorded stays in memory until <see cref="Reload"/>.</summary>
    private bool _writesHeld;
    private bool _letGo;
    /// <summary>Another daemon serves this one's path, and the file is its (<see cref="GiveUp"/>).</summary>
    private bool _anothers;
    /// <summary>Each item's run as the file last had it, as far as is known here: another daemon may have written since.</summary>
    private Dictionary<string, RunMark> _known = new(StringComparer.Ordinal);
    /// <summary>After <see cref="GiveUp"/>: what became of this daemon's own runs and is not in the file yet, with the start each is of.</summary>
    private readonly Dictionary<string, (DateTime? StartedAt, BacklogItem Item)> _ownRuns = new(StringComparer.Ordinal);
    /// <summary>What the file does not have yet: ids put or removed since the last write that worked.</summary>
    private readonly HashSet<string> _unsavedItems = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unsavedSources = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unsavedSlots = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unsavedThreadSlots = new(StringComparer.Ordinal);
    private readonly HashSet<(string ItemId, DateTime StartedAt)> _unsavedRuns = [];
    private bool _unsavedPause;
    private PlanSettings _plans = PlanSettings.Default;
    private bool _unsavedPlans;

    /// <summary>This daemon, as its items name it (<see cref="BacklogItem.DaemonInstanceId"/>).</summary>
    public string InstanceId { get; set; } = SessionServer.InstanceId;

    /// <summary>What tells one run of an item, and how far it is, from another.</summary>
    private readonly record struct RunMark(string State, string? Daemon, string? ProcessId, DateTime? StartedAt)
    {
        public static RunMark Of(BacklogItem i) => new(i.State, i.DaemonInstanceId, i.ProcessId, i.StartedAt);
        public bool IsActive => State is BacklogStates.Starting or BacklogStates.Running;
    }

    private static Dictionary<string, RunMark> MarksOf(Dictionary<string, BacklogItem> items) =>
        items.ToDictionary(i => i.Key, i => RunMark.Of(i.Value), StringComparer.Ordinal);

    /// <param name="path">The database; null keeps the backlog in memory (tests).</param>
    public BacklogStore(string? path)
    {
        _path = path;
        if (path is null) return;
        _hadFile = new FileInfo(path) is { Exists: true, Length: > 0 };
        try
        {
            Prepare();
            using var db = Open();
            (_items, _sources, _slots, _threadSlots, _runs, _pause) = ReadAll(db);
            _known = MarksOf(_items);
            _plans = ReadPlans(db);
            _persistent = true;
        }
        catch (Exception ex) { NotSaved(ex, "could not be opened"); }
    }

    /// <summary>Throws for a file a newer build has changed: this one must neither read nor write it.</summary>
    private static void EnsureReadable(SqliteConnection db)
    {
        using var v = db.CreateCommand();
        v.CommandText = "PRAGMA user_version";
        var version = Convert.ToInt32(v.ExecuteScalar());
        if (version > SchemaVersion)
            throw new NewerSchemaException($"backlog.db is schema {version}; this daemon reads {SchemaVersion}");
    }

    /// <summary>
    /// Creates what the file lacks, after <see cref="EnsureReadable"/>; nothing else makes the file. True when it had no items table:
    /// the file is new. All of it or nothing: a file with some of its tables would pass for a backlog that is empty.
    /// </summary>
    private bool Prepare()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using var db = Open(create: true);
        Exec(db, "PRAGMA journal_mode = WAL");
        Exec(db, "PRAGMA synchronous = NORMAL");
        EnsureReadable(db);
        var isNew = false;
        InTransaction(db, () =>
        {
            isNew = !HasItems(db);
            Exec(db, "CREATE TABLE IF NOT EXISTS items(id TEXT PRIMARY KEY, item_json TEXT NOT NULL)");
            Exec(db, "CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL)");
            // Configured sources (DESIGN.md §8): a table an older build never reads, so no version move.
            Exec(db, "CREATE TABLE IF NOT EXISTS sources(id TEXT PRIMARY KEY, source_json TEXT NOT NULL)");
            // The slots of agents at rest (DESIGN.md §5.2), for the next daemon. An older build leaves them alone: no version move.
            Exec(db, "CREATE TABLE IF NOT EXISTS slots(id TEXT PRIMARY KEY, slot_json TEXT NOT NULL)");
            // The same of chat threads (docs/design/chat-threads.md §3.8): apart, since a slot of no item is dropped from the table above.
            Exec(db, "CREATE TABLE IF NOT EXISTS thread_slots(id TEXT PRIMARY KEY, slot_json TEXT NOT NULL)");
            // How long started items held their slot (BacklogPlan): kept apart, since ended items are cleared. No version move either.
            Exec(db, "CREATE TABLE IF NOT EXISTS runs(item_id TEXT NOT NULL, started_at TEXT NOT NULL, run_json TEXT NOT NULL, PRIMARY KEY(item_id, started_at))");
            Exec(db, $"PRAGMA user_version = {SchemaVersion}");
        });
        _hadFile = true;
        return isNew;
    }

    private static bool HasItems(SqliteConnection db)
    {
        using var known = db.CreateCommand();
        known.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'items'";
        return Convert.ToInt32(known.ExecuteScalar()) > 0;
    }

    /// <summary>Whether the file is there and holds a backlog, be it an empty one: a file that was emptied does not.</summary>
    private bool HoldsABacklog()
    {
        if (!File.Exists(_path)) return false;
        using var db = Open();
        return HasItems(db);
    }

    /// <summary>A plain BEGIN/COMMIT: the commands then need no SqliteTransaction handed to each.</summary>
    private static void InTransaction(SqliteConnection db, Action work)
    {
        Exec(db, "BEGIN IMMEDIATE");
        try
        {
            work();
            Exec(db, "COMMIT");
        }
        catch
        {
            try { Exec(db, "ROLLBACK"); } catch (SqliteException) { /* already rolled back */ }
            throw;
        }
    }

    private static (Dictionary<string, BacklogItem> Items, Dictionary<string, BacklogSourceConfig> Sources, Dictionary<string, RestingAgent> Slots, Dictionary<string, RestingThread> ThreadSlots, List<BacklogRun> Runs, BacklogPause Pause) ReadAll(SqliteConnection db)
    {
        var items = ReadRows<BacklogItem>(db, "SELECT item_json FROM items", i => i.Id);
        return (items,
            ReadRows<BacklogSourceConfig>(db, "SELECT source_json FROM sources", s => s.Id),
            ReadRows<RestingAgent>(db, "SELECT slot_json FROM slots", s =>
                s is { ItemId: { } id, Slot: not null } && items.TryGetValue(id, out var item) && item.ProcessId == s.ProcessId && item.DaemonInstanceId == s.Daemon ? id : ""),
            ReadRows<RestingThread>(db, "SELECT slot_json FROM thread_slots", t => t.Slot is null ? "" : t.ProcessId),
            ReadRuns(db),
            ReadPause(db));
    }

    /// <summary>The newest <see cref="MaxRuns"/>, oldest first, as they are added.</summary>
    private static List<BacklogRun> ReadRuns(SqliteConnection db)
    {
        var runs = new List<BacklogRun>();
        using var read = db.CreateCommand();
        read.CommandText = "SELECT run_json FROM runs ORDER BY started_at DESC LIMIT $max";
        read.Parameters.AddWithValue("$max", MaxRuns);
        using var r = read.ExecuteReader();
        while (r.Read())
            if (ReadRun(r.GetString(0)) is { } run) runs.Add(run);
        runs.Reverse();
        return runs;
    }

    /// <summary>One table of JSON rows by id; a row this build cannot read is left where it is and not shown.</summary>
    private static Dictionary<string, T> ReadRows<T>(SqliteConnection db, string sql, Func<T, string> idOf) where T : class
    {
        var rows = new Dictionary<string, T>(StringComparer.Ordinal);
        using var read = db.CreateCommand();
        read.CommandText = sql;
        using var r = read.ExecuteReader();
        while (r.Read())
        {
            T? row;
            try { row = JsonSerializer.Deserialize<T>(r.GetString(0), Json); }
            catch (JsonException) { row = null; }
            if (row is null || string.IsNullOrEmpty(idOf(row))) continue;
            rows[idOf(row)] = row;
        }
        return rows;
    }

    /// <summary>
    /// Takes the file's rows over what is in memory: another daemon wrote it last (a live upgrade, or one that failed after its
    /// successor had started). What a failed write left only in memory stays with <paramref name="keepUnsaved"/>; without it the
    /// other daemon is right about everything. A file that cannot be read leaves the memory as it was, and takes no change
    /// until it is read (<see cref="Commit"/>); one that could not be opened at this daemon's start is tried again. One that has gone
    /// missing, or was emptied, is made again from memory, except where the other daemon is right: then it counts as not read. What was held
    /// back since <see cref="HoldWrites"/> is written. Returns the items that differ now, and the ids that are gone.
    /// </summary>
    public (IReadOnlyList<BacklogItem> Changed, IReadOnlyList<string> Gone) Reload(bool keepUnsaved)
    {
        lock (_lock)
        {
            if (_anothers) return ([], []);
            _writesHeld = false;
            if (_path is null || _letGo) return ([], []);
            if (!keepUnsaved)
            {
                _unsavedItems.Clear();
                _unsavedSources.Clear();
                _unsavedSlots.Clear();
                _unsavedThreadSlots.Clear();
                _unsavedRuns.Clear();
                _unsavedPause = _unsavedPlans = false;
            }
            try
            {
                // A file that went away or was emptied meanwhile says nothing about what was in it. Memory does, unless it is the older one.
                var isThere = HoldsABacklog();
                if (_hadFile && !keepUnsaved && !isThere) throw new FileNotFoundException("the file is missing, or empty", _path);
                if ((!_persistent || !isThere) && Prepare() && keepUnsaved) MarkAllUnsaved();
                using var db = Open();
                EnsureReadable(db);
                var (before, sources, slots, threadSlots, runs, pause) = (_items, _sources, _slots, _threadSlots, _runs, _pause);
                (_items, _sources, _slots, _threadSlots, _runs, _pause) = ReadAll(db);
                _known = MarksOf(_items);
                if (!_unsavedPlans) _plans = ReadPlans(db);
                _persistent = true;
                Saved();
                Keep(_unsavedItems, before, _items);
                Keep(_unsavedSources, sources, _sources);
                Keep(_unsavedSlots, slots, _slots);
                Keep(_unsavedThreadSlots, threadSlots, _threadSlots);
                foreach (var run in runs.Where(r => _unsavedRuns.Contains(KeyOf(r)))) KeepRun(run);
                if (_unsavedPause) _pause = pause;
                if (HasUnsaved) Save();
                static string Text(BacklogItem i) => JsonSerializer.Serialize(i, Json);
                return (_items.Values.Where(i => !before.TryGetValue(i.Id, out var was) || Text(was) != Text(i)).ToList(),
                    before.Keys.Where(id => !_items.ContainsKey(id)).ToList());
            }
            catch (Exception ex)
            {
                _persistent = false;
                NotSaved(ex, "could not be read again; going on with what is in memory");
                return ([], []);
            }
        }

        static void Keep<T>(HashSet<string> unsaved, Dictionary<string, T> memory, Dictionary<string, T> read)
        {
            foreach (var id in unsaved)
                if (memory.TryGetValue(id, out var mine)) read[id] = mine;
                else read.Remove(id);
        }
    }

    /// <summary>
    /// Writes everything this daemon holds, so that the next one reads what is true: a write that failed earlier, and whatever a
    /// successor put there while it started. False when the file does not take it, or could not be opened
    /// and there is something to lose. A backlog without a file has nothing to write.
    /// </summary>
    public bool SaveAll()
    {
        lock (_lock)
        {
            if (_path is null) return true;
            if (_anothers) return SaveOwnRuns();
            if (!_persistent) return NothingToLose;
            MarkAllUnsaved();
            return Save();
        }
    }

    private void MarkAllUnsaved()
    {
        _unsavedItems.UnionWith(_items.Keys);
        _unsavedSources.UnionWith(_sources.Keys);
        _unsavedSlots.UnionWith(_slots.Keys);
        _unsavedThreadSlots.UnionWith(_threadSlots.Keys);
        _unsavedRuns.UnionWith(_runs.Select(KeyOf));
        _unsavedPause = _unsavedPlans = true;
    }

    /// <summary>The file is another daemon's from here on: nothing this one still records reaches it.</summary>
    public void LetGo() { lock (_lock) (_persistent, _letGo) = (false, true); }

    /// <summary>
    /// From when the other daemon may write until it is known who serves: what ends here meanwhile is kept in memory, so an old
    /// row never replaces a newer one of the other daemon. <see cref="Reload"/> ends it. Everything is written first, in case the
    /// file was lost since the last <see cref="SaveAll"/>; false when it does not take that, and nothing is held then: the other
    /// daemon must not go by this file.
    /// </summary>
    public bool HoldWrites()
    {
        lock (_lock) return _anothers ? SaveAll() : _writesHeld = SaveAll();
    }

    /// <summary>
    /// Another daemon serves this one's path: the file is its from now on, and what this one holds of the queue is old. All that
    /// still reaches the file from here is what becomes of the runs this daemon began (<see cref="SaveOwnRuns"/>). Writes nothing
    /// itself: whoever calls may have terminals waiting.
    /// </summary>
    public void GiveUp()
    {
        lock (_lock)
        {
            if (_anothers) return;
            _anothers = true;
            foreach (var id in _unsavedItems)
                if (_items.TryGetValue(id, out var item)) NoteOwnRun(item);
            _unsavedItems.Clear();
            _unsavedSources.Clear();
            _unsavedSlots.Clear();
            _unsavedThreadSlots.Clear();
            _unsavedRuns.Clear();
            _unsavedPause = _unsavedPlans = false;
        }
    }

    private void NoteOwnRun(BacklogItem item)
    {
        if (!_known.TryGetValue(item.Id, out var run) || run.Daemon != InstanceId || !run.IsActive || run == RunMark.Of(item)) return;
        _ownRuns[item.Id] = (run.StartedAt, item);
    }

    /// <summary>
    /// Writes what became of this daemon's own runs into the other daemon's file: only what a run changes, and only where the row
    /// still names this daemon and that start. A row that was changed meanwhile, or is gone, is left alone.
    /// </summary>
    private bool SaveOwnRuns()
    {
        if (_ownRuns.Count == 0 || _letGo || _path is null) return true;
        try
        {
            var gone = new List<string>();
            using (var db = Open())
                InTransaction(db, () =>
                {
                    EnsureReadable(db);
                    foreach (var (id, (startedAt, item)) in _ownRuns)
                        if (!SaveOwnRun(db, id, startedAt, item)) gone.Add(id);
                });
            foreach (var id in gone) ServerLog.Log($"backlog: {id} was changed by the other session server; how its run here went on is not written");
            foreach (var (id, (_, item)) in _ownRuns) _known[id] = RunMark.Of(item) with { Daemon = InstanceId };
            _ownRuns.Clear();
            Saved();
            return true;
        }
        catch (Exception ex)
        {
            NotSaved(ex, "was not written");
            return false;
        }
    }

    private bool SaveOwnRun(SqliteConnection db, string id, DateTime? startedAt, BacklogItem item)
    {
        // A merge patch: null takes a field out. The row goes on naming this daemon, which nobody asks of one that waits or is over.
        var run = new Dictionary<string, object?>
        {
            ["state"] = item.State, ["reason"] = item.Reason, ["processId"] = item.ProcessId, ["attempts"] = item.Attempts,
            ["notBefore"] = item.NotBefore, ["startedAt"] = item.StartedAt, ["endedAt"] = item.EndedAt, ["exitCode"] = item.ExitCode,
            ["ranIn"] = item.RanIn, ["mayBeRunning"] = item.MayBeRunning, ["worktreeState"] = item.WorktreeState,
            ["conversation"] = item.Conversation, ["lastMessage"] = item.LastMessage,
            ["close"] = item.Close is null ? null : JsonSerializer.SerializeToNode(item.Close, WithNulls),
            ["silence"] = item.Silence is null ? null : JsonSerializer.SerializeToNode(item.Silence, WithNulls),
            ["refusedStep"] = item.RefusedStep is null ? null : JsonSerializer.SerializeToNode(item.RefusedStep, WithNulls),
        };
        // Claimed for a start that had no terminal on record yet: whoever serves the path renews it, or gives it back.
        if (startedAt is null && item.Lease is { } lease) run["lease"] = JsonSerializer.SerializeToNode(lease, WithNulls);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE items SET item_json = json_patch(item_json, $run) WHERE id = $id AND item_json ->> '$.daemonInstanceId' = $daemon"
            + $" AND item_json ->> '$.state' IN ('{BacklogStates.Starting}', '{BacklogStates.Running}') AND item_json ->> '$.startedAt' IS $at";
        cmd.Parameters.AddWithValue("$run", JsonSerializer.Serialize(run));
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$daemon", InstanceId);
        cmd.Parameters.AddWithValue("$at", startedAt is { } at ? JsonSerializer.SerializeToElement(at).GetString() : DBNull.Value);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// Reads again how the runs of these items are, which another daemon writes, and takes that over: each that differs, before and
    /// after; null after when that daemon has taken it out. Null when the file could not be asked.
    /// </summary>
    public IReadOnlyList<(BacklogItem Was, BacklogItem? Now)>? TakeRuns(IEnumerable<string> ids)
    {
        lock (_lock)
        {
            if (_path is null) return [];
            if (!_persistent || _writesHeld || _anothers || !File.Exists(_path)) return null;
            var news = new List<(BacklogItem, BacklogItem?)>();
            try
            {
                using var db = Open();
                foreach (var id in ids)
                {
                    if (!_items.TryGetValue(id, out var mine)) continue;
                    var known = _known.TryGetValue(id, out var k) ? k : (RunMark?)null;
                    if (!TryReadItem(db, id, out var there))
                    {
                        if (known is not { IsActive: true } run || run.Daemon == InstanceId) continue;
                        _items.Remove(id);
                        _known.Remove(id);
                        _unsavedItems.Remove(id);
                        news.Add((mine, null));
                        continue;
                    }
                    if (there?.DaemonInstanceId is not { } daemon || daemon == InstanceId) continue;
                    // As it was: a change made here since, which could not be saved yet, stands.
                    if (known == RunMark.Of(there)) continue;
                    var now = WithRunOf(mine, there);
                    _items[id] = now;
                    _known[id] = RunMark.Of(there);
                    news.Add((mine, now));
                }
                return news;
            }
            catch (SqliteException ex)
            {
                ServerLog.Log($"backlog: what another session server runs could not be read ({ex.Message})");
                return null;
            }
        }
    }

    private static BacklogItem? StoredItem(SqliteConnection db, string id) => TryReadItem(db, id, out var item) ? item : null;

    /// <summary>False when the file has no such row; a null item is one that cannot be read.</summary>
    private static bool TryReadItem(SqliteConnection db, string id, out BacklogItem? item)
    {
        item = null;
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT item_json FROM items WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        if (cmd.ExecuteScalar() is not string json) return false;
        try { item = JsonSerializer.Deserialize<BacklogItem>(json, Json); }
        catch (JsonException) { }
        return true;
    }

    /// <summary>An item as it is here, with the run another daemon has written.</summary>
    private static BacklogItem WithRunOf(BacklogItem mine, BacklogItem there) => mine with
    {
        State = there.State, Reason = there.Reason, ProcessId = there.ProcessId, DaemonInstanceId = there.DaemonInstanceId, Owner = there.Owner,
        Attempts = there.Attempts, NotBefore = there.NotBefore, StartAskedAt = there.StartAskedAt, StartAskedByUser = there.StartAskedByUser, StartedAt = there.StartedAt,
        EndedAt = there.EndedAt, ExitCode = there.ExitCode, MayBeRunning = there.MayBeRunning, Checkout = there.Checkout, RanIn = there.RanIn,
        PermissionsSkipped = there.PermissionsSkipped, Agent = there.Agent, AgentPicked = there.AgentPicked, Conversation = there.Conversation,
        Close = there.Close, ToSettle = there.ToSettle, StayOpen = there.StayOpen, Reopened = there.Reopened, ReopenedAt = there.ReopenedAt, Begin = there.Begin, LastMessage = there.LastMessage, RefusedStep = there.RefusedStep,
        Worktree = there.Worktree, WorktreeState = there.WorktreeState, KeptWorktrees = there.KeptWorktrees, ReleasedFiles = there.ReleasedFiles,
        // Taken by the daemon that started it; from then on the one that serves the path renews it.
        Lease = mine is { State: BacklogStates.Running, Lease: { } renewed } ? renewed : there.Lease,
    };

    /// <summary>The item is in a run of another daemon that is not known here.</summary>
    private sealed class RunTakenException(BacklogItem there) : Exception
    {
        public BacklogItem There { get; } = there;
    }

    private void TakeOver(BacklogItem there)
    {
        ServerLog.Log($"backlog: {there.Id} is {there.State} in another session server; what this one had of it is dropped");
        _items[there.Id] = there;
        _known[there.Id] = RunMark.Of(there);
        _unsavedItems.Remove(there.Id);
    }

    /// <summary>
    /// Writes what an earlier write failed to, and everything when the file has gone missing: a restart would find an empty
    /// backlog. False when there is something the file does not take.
    /// </summary>
    public bool Flush()
    {
        lock (_lock)
        {
            if (_path is null) return true;
            if (_anothers) return SaveOwnRuns();
            if (!_persistent) return NothingToLose;
            if (!_writesHeld && !File.Exists(_path)) MarkAllUnsaved();
            return !HasUnsaved || Save();
        }
    }

    /// <summary>For a backlog whose file could not be opened. How long runs took is not asked: a few measures never stop an upgrade.</summary>
    private bool NothingToLose => _items.Count == 0 && _sources.Count == 0 && !_pause.Global && _pause.Projects.Count == 0;

    private bool HasUnsaved => _unsavedPause || _unsavedPlans || _unsavedItems.Count + _unsavedSources.Count + _unsavedSlots.Count + _unsavedThreadSlots.Count + _unsavedRuns.Count > 0;

    public bool IsPersistent { get { lock (_lock) return _persistent; } }

    /// <summary>Why nothing can be saved at the moment, in the user's words; null when the last write worked, or there is no file.</summary>
    public string? SaveError { get { lock (_lock) return _saveError; } }

    private string? _saveError;

    /// <summary>
    /// A change somebody asks for, in one transaction: true when it is saved. False when the file does not take it, and then
    /// nothing is changed in memory either, so that no caller is told of a change a restart would undo.
    /// </summary>
    public bool Commit(IReadOnlyList<BacklogItem>? put = null, IReadOnlyList<string>? remove = null,
        IReadOnlyList<BacklogSourceConfig>? sources = null, string? removeSource = null, BacklogPause? pause = null, PlanSettings? plans = null)
    {
        lock (_lock)
        {
            // Not even tried: the file has never been read (its rows are not known here), or it is another daemon's.
            if (_anothers || _path is not null && (!_persistent || _writesHeld)) return false;
            var before = (Items: new Dictionary<string, BacklogItem>(_items, StringComparer.Ordinal),
                Sources: new Dictionary<string, BacklogSourceConfig>(_sources, StringComparer.Ordinal), Pause: _pause, Plans: _plans);
            foreach (var i in put ?? [])
            {
                _items[i.Id] = i;
                _unsavedItems.Add(i.Id);
            }
            foreach (var id in remove ?? [])
                if (_items.Remove(id)) _unsavedItems.Add(id);
            foreach (var source in sources ?? [])
            {
                _sources[source.Id] = source;
                _unsavedSources.Add(source.Id);
            }
            if (removeSource is not null && _sources.Remove(removeSource)) _unsavedSources.Add(removeSource);
            if (pause is not null) (_pause, _unsavedPause) = (pause, true);
            if (plans is not null) (_plans, _unsavedPlans) = (plans, true);
            BacklogItem? taken = null;
            try { if (_path is null || Save(commit: true)) return true; }
            catch (RunTakenException ex) { taken = ex.There; }
            // The marks stay: a commit that failed may still have reached the file, and the next write puts there what is true.
            (_items, _sources, _pause, _plans) = before;
            if (taken is not null) TakeOver(taken);
            return false;
        }
    }

    public IReadOnlyList<BacklogItem> List() { lock (_lock) return _items.Values.ToList(); }

    public BacklogItem? Get(string id) { lock (_lock) return _items.GetValueOrDefault(id); }

    public BacklogPause Pause { get { lock (_lock) return _pause; } }

    public PlanSettings Plans { get { lock (_lock) return _plans; } }

    /// <summary>Records what became of items. It has happened, so it stands in memory when the file does not take it yet.</summary>
    public void Put(params BacklogItem[] items)
    {
        lock (_lock)
        {
            foreach (var i in items)
            {
                _items[i.Id] = i;
                if (_anothers) NoteOwnRun(i);
                else _unsavedItems.Add(i.Id);
            }
            SaveUnlessFailing();
        }
    }

    /// <summary>
    /// While the last write failed, only a tick (<see cref="Flush"/>) and what somebody asks for try again: each try can wait for
    /// as long as another program holds the file, and whoever records an end would wait that long for every one.
    /// </summary>
    private void SaveUnlessFailing()
    {
        if (_saveError is not null) return;
        if (_anothers) SaveOwnRuns();
        else Save();
    }

    /// <summary>As <see cref="Put"/>, for an item that is gone whether or not the file takes it.</summary>
    public bool Remove(string id)
    {
        lock (_lock)
        {
            if (!_items.Remove(id)) return false;
            if (_anothers) return true;
            _unsavedItems.Add(id);
            SaveUnlessFailing();
            return true;
        }
    }

    /// <summary>The slot of the agent that runs the item now, as last seen by this daemon or the one before it; null: it works, or is not known.</summary>
    public RestingAgent? RestOf(BacklogItem item)
    {
        lock (_lock) return _slots.TryGetValue(item.Id, out var rest) && rest.ProcessId == item.ProcessId ? rest : null;
    }

    /// <summary>What a look at the agents saw: every one that rests. Only what differs is written, so a look that saw nothing new writes nothing.</summary>
    public void SetSlots(IReadOnlyCollection<RestingAgent> resting)
    {
        lock (_lock)
        {
            var now = resting.ToDictionary(r => r.ItemId, StringComparer.Ordinal);
            var changed = now.Values.Where(r => _slots.GetValueOrDefault(r.ItemId) != r).Select(r => r.ItemId)
                .Concat(_slots.Keys.Where(id => !now.ContainsKey(id))).ToList();
            _slots = now;
            if (changed.Count == 0 || _anothers) return;
            _unsavedSlots.UnionWith(changed);
            SaveUnlessFailing();
        }
    }

    /// <summary>The slot of the thread that runs as <paramref name="processId"/>, as last seen by this daemon or the one before it; null: it works, or is not known.</summary>
    public BacklogSlot? ThreadSlotOf(string processId)
    {
        lock (_lock) return _threadSlots.GetValueOrDefault(processId)?.Slot;
    }

    /// <summary>The file says of this thread what this daemon last saw. Not while a write fails, nor when the file is another daemon's.</summary>
    public bool KeepsThreadSlot(string processId)
    {
        lock (_lock) return !_anothers && _saveError is null && !_unsavedThreadSlots.Contains(processId);
    }

    /// <summary>
    /// What a look at one thread saw; null: it does not rest. One at a time, unlike <see cref="SetSlots"/>: a thread whose terminal is not
    /// here yet keeps its row. Only what differs is written.
    /// </summary>
    public void SetThreadSlot(string processId, BacklogSlot? slot)
    {
        lock (_lock)
        {
            if (_threadSlots.GetValueOrDefault(processId)?.Slot == slot) return;
            List<string> changed = [processId];
            if (slot is null) _threadSlots.Remove(processId);
            else
            {
                _threadSlots[processId] = new RestingThread(processId, slot);
                if (_threadSlots.Count > MaxThreadSlots)
                {
                    var oldest = _threadSlots.Values.Where(t => t.ProcessId != processId).MinBy(t => t.Slot.SeenAt)!.ProcessId;
                    _threadSlots.Remove(oldest);
                    changed.Add(oldest);
                }
            }
            if (_anothers) return;
            _unsavedThreadSlots.UnionWith(changed);
            SaveUnlessFailing();
        }
    }

    public IReadOnlyList<BacklogRun> Runs() { lock (_lock) return _runs.ToList(); }

    /// <summary>Keeps how long a run held its slot, once per start of an item; the oldest go past <see cref="MaxRuns"/>.</summary>
    public void AddRun(BacklogRun run)
    {
        lock (_lock)
        {
            if (!KeepRun(run) || _anothers) return;
            _unsavedRuns.Add(KeyOf(run));
            SaveUnlessFailing();
        }
    }

    private static (string ItemId, DateTime StartedAt) KeyOf(BacklogRun run) => (run.ItemId, run.StartedAt);

    /// <summary>Adds a run in memory; false when that start is measured already.</summary>
    private bool KeepRun(BacklogRun run)
    {
        if (_runs.Any(r => KeyOf(r) == KeyOf(run))) return false;
        _runs.Add(run);
        if (_runs.Count <= MaxRuns) return true;
        var oldest = _runs.MinBy(r => r.StartedAt)!;
        _runs.Remove(oldest);
        _unsavedRuns.Remove(KeyOf(oldest));
        return oldest != run;
    }

    private void SaveRuns(SqliteConnection db)
    {
        if (_unsavedRuns.Count == 0) return;
        foreach (var run in _runs.Where(r => _unsavedRuns.Contains(KeyOf(r))).ToList())
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO runs(item_id, started_at, run_json) VALUES($id, $at, $j)";
            cmd.Parameters.AddWithValue("$id", run.ItemId);
            cmd.Parameters.AddWithValue("$at", StartKey(run));
            cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(run, Json));
            // Already measured by the daemon before this one: its measure stands, here too.
            if (cmd.ExecuteNonQuery() == 0 && StoredRun(db, run) is { } stored) _runs[_runs.IndexOf(run)] = stored;
        }
        using var trim = db.CreateCommand();
        trim.CommandText = "DELETE FROM runs WHERE started_at < (SELECT started_at FROM runs ORDER BY started_at DESC LIMIT 1 OFFSET $last)";
        trim.Parameters.AddWithValue("$last", MaxRuns - 1);
        trim.ExecuteNonQuery();
    }

    /// <summary>
    /// A project's measured runs under its new key, in the file and here. False when the file does not take it, and then nothing
    /// is changed. A row is written once and never again, so this is the only change to one.
    /// </summary>
    public bool MoveRuns(string from, string to)
    {
        lock (_lock)
        {
            if (_anothers || _path is not null && (!_persistent || _writesHeld)) return false;
            if (_runs.TrueForAll(r => r.Project != from)) return true;
            try
            {
                if (_path is not null)
                {
                    using var db = Open();
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = "UPDATE runs SET run_json = json_set(run_json, '$.project', $to) WHERE json_extract(run_json, '$.project') = $from";
                    cmd.Parameters.AddWithValue("$from", from);
                    cmd.Parameters.AddWithValue("$to", to);
                    cmd.ExecuteNonQuery();
                }
            }
            catch (SqliteException ex)
            {
                NotSaved(ex, "not written");
                return false;
            }
            _runs = [.. _runs.Select(r => r.Project == from ? r with { Project = to } : r)];
            return true;
        }
    }

    private static BacklogRun? StoredRun(SqliteConnection db, BacklogRun run)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT run_json FROM runs WHERE item_id = $id AND started_at = $at";
        cmd.Parameters.AddWithValue("$id", run.ItemId);
        cmd.Parameters.AddWithValue("$at", StartKey(run));
        return cmd.ExecuteScalar() is string json ? ReadRun(json) : null;
    }

    private static BacklogRun? ReadRun(string json)
    {
        try { return JsonSerializer.Deserialize<BacklogRun>(json, Json) is { ItemId.Length: > 0, Project.Length: > 0, Agent.Length: > 0, HeldSeconds: >= 0 } run ? run : null; }
        catch (JsonException) { return null; }
    }

    private static string StartKey(BacklogRun run) => run.StartedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    public IReadOnlyList<BacklogSourceConfig> Sources() { lock (_lock) return _sources.Values.OrderBy(s => s.CreatedAt).ThenBy(s => s.Id, StringComparer.Ordinal).ToList(); }

    public BacklogSourceConfig? Source(string id) { lock (_lock) return _sources.GetValueOrDefault(id); }

    private const string PlansKey = "plans";

    private static PlanSettings ReadPlans(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", PlansKey);
        if (cmd.ExecuteScalar() is not string text) return PlanSettings.Default;
        try { return JsonSerializer.Deserialize<PlanSettings>(text, Json) is { Shared: not null } read ? read : PlanSettings.Default; }
        catch (JsonException ex)
        {
            ServerLog.Log($"backlog: the settings for plans can't be read, so the usual ones hold ({ex.Message})");
            return PlanSettings.Default;
        }
    }

    private static BacklogPause ReadPause(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM meta WHERE key IN ('paused.global', 'paused.projects')";
        using var r = cmd.ExecuteReader();
        var global = false;
        var projects = new HashSet<string>(StringComparer.Ordinal);
        while (r.Read())
        {
            if (r.GetString(0) == "paused.global") global = r.GetString(1) == "1";
            else
            {
                try
                {
                    foreach (var p in JsonSerializer.Deserialize<string[]>(r.GetString(1)) ?? []) projects.Add(p);
                }
                catch (JsonException) { /* an unreadable list pauses nothing extra; the global switch still holds */ }
            }
        }
        return new BacklogPause(global, projects);
    }

    private static void SetMeta(SqliteConnection db, string key, string value)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = $v";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Writes what the file does not have yet, in one transaction. False when it does not take it: <see cref="SaveError"/> says
    /// why, and the next write carries it too. A file that is gone, or was put there empty, is made again with everything.
    /// </summary>
    /// <param name="commit">Refused as a whole, by <see cref="RunTakenException"/>, when another daemon runs one of the items; else that item is left out.</param>
    private bool Save(bool commit = false)
    {
        if (!_persistent || _writesHeld || _anothers) return false;
        try
        {
            try { WriteUnsaved(); }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 1 or 14)
            {
                if (!Prepare()) throw;
                MarkAllUnsaved();
                WriteUnsaved();
            }
            _unsavedItems.Clear();
            _unsavedSources.Clear();
            _unsavedSlots.Clear();
            _unsavedThreadSlots.Clear();
            _unsavedRuns.Clear();
            _unsavedPause = _unsavedPlans = false;
            Saved();
            return true;
        }
        catch (RunTakenException ex) when (!commit)
        {
            TakeOver(ex.There);
            return Save();
        }
        catch (Exception ex) when (ex is not RunTakenException)
        {
            NotSaved(ex, "was not written");
            return false;
        }
    }

    /// <summary>
    /// One item, beside another daemon that may be writing too: this one's path can have been taken a few seconds before it notices, and
    /// the daemon that took it reads items that one still runs. A run is written by whoever runs it. When the file has a run of
    /// another daemon that is not the one known here, a change of anything else goes beside it, and a change of the run, or a removal, is refused.
    /// </summary>
    /// <returns>The run the file has now, when that is what is known here.</returns>
    private RunMark? SaveItem(SqliteConnection db, string id, BacklogItem? mine)
    {
        if (StoredItem(db, id) is { DaemonInstanceId: { } daemon } there && daemon != InstanceId)
        {
            var (run, known) = (RunMark.Of(there), _known.TryGetValue(id, out var k) ? k : (RunMark?)null);
            if (mine is null)
            {
                if (run.IsActive && run != known) throw new RunTakenException(there);
            }
            else if (run != known && run != RunMark.Of(mine))
            {
                if (RunMark.Of(mine) != known) throw new RunTakenException(there);
                SaveRow(db, "items", "item_json", id, WithRunOf(mine, there));
                return null; // TakeRuns tells of it
            }
        }
        SaveRow(db, "items", "item_json", id, mine);
        return mine is null ? null : RunMark.Of(mine);
    }

    private void WriteUnsaved()
    {
        using var db = Open();
        var written = new Dictionary<string, RunMark?>(StringComparer.Ordinal);
        InTransaction(db, () =>
        {
            foreach (var id in _unsavedItems) written[id] = SaveItem(db, id, _items.GetValueOrDefault(id));
            foreach (var id in _unsavedSources) SaveRow(db, "sources", "source_json", id, _sources.GetValueOrDefault(id));
            foreach (var id in _unsavedSlots) SaveRow(db, "slots", "slot_json", id, _slots.GetValueOrDefault(id));
            foreach (var id in _unsavedThreadSlots) SaveRow(db, "thread_slots", "slot_json", id, _threadSlots.GetValueOrDefault(id));
            SaveRuns(db);
            if (_unsavedPause)
            {
                SetMeta(db, "paused.global", _pause.Global ? "1" : "0");
                SetMeta(db, "paused.projects", JsonSerializer.Serialize(_pause.Projects.OrderBy(p => p, StringComparer.Ordinal)));
            }
            if (_unsavedPlans) SetMeta(db, PlansKey, JsonSerializer.Serialize(_plans, Json));
        });
        foreach (var (id, run) in written)
            if (run is { } now) _known[id] = now;
            else if (!_items.ContainsKey(id)) _known.Remove(id);
    }

    /// <summary>Notes why, and logs it once for as long as it stays the same: it is tried again on every tick.</summary>
    private void NotSaved(Exception ex, string what)
    {
        var why = $"Can't save the backlog: {WhyOf(ex)}";
        if (why != _saveError) ServerLog.Log($"backlog: {_path} {what} ({ex.GetType().Name}: {ex.Message})");
        _saveError = why;
    }

    private void Saved()
    {
        if (_saveError is not null) ServerLog.Log($"backlog: {_path} is saved again");
        _saveError = null;
    }

    internal static string WhyOf(Exception ex) =>
        ex is NewerSchemaException ? "its file was written by a newer version of BeagleTerm" : Store.StoreFault.WhyOf(ex);

    private sealed class NewerSchemaException(string message) : Exception(message);

    /// <summary>One row as it is in memory: written, or deleted when it is gone there.</summary>
    private static void SaveRow<T>(SqliteConnection db, string table, string column, string id, T? row) where T : class
    {
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$id", id);
        if (row is null) cmd.CommandText = $"DELETE FROM {table} WHERE id = $id";
        else
        {
            cmd.CommandText = $"INSERT INTO {table}(id, {column}) VALUES($id, $j) ON CONFLICT(id) DO UPDATE SET {column} = $j";
            cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(row, Json));
        }
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// How long a write waits for another program to let go of the file. Only shortly once a write has failed: everything else
    /// that asks for the backlog waits as long, on every tick.
    /// </summary>
    private int LockWaitSeconds => _saveError is null ? 5 : 1;

    private SqliteConnection Open(bool create = false)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite, Pooling = false,
            // The library itself tries a busy command again for this long, whatever busy_timeout says.
            DefaultTimeout = LockWaitSeconds,
        }.ToString());
        db.Open();
        Exec(db, $"PRAGMA busy_timeout = {LockWaitSeconds * 1000}");
        return db;
    }

    private static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
