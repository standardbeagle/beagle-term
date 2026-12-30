using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeagleTerm.Terminal;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Which process each terminal tile was started as, so that its command runs once however many windows ask for it
/// (<c>process.spawn {startOf, replaces}</c>; tests/Statewalk/models/tile-start-race.kdl).
///
/// <para>
/// A tile is on its desktop before its command is started, so a window that opens in between finds one that nobody seems to
/// have started, and asks for it as well. Only the daemon sees both requests. A request names the tile and the process the
/// tile had when the request was made (none, for a first start; the one that went, for a restart). It starts the command only
/// while that is still the tile's process. Otherwise another window was first, and the request is given what that one started,
/// also when it has ended since: a command that took a second must not run again for a window that took two.
/// </para>
///
/// <para>
/// A restart of a terminal that a stop or replace cut off also counts for the terminal it continues
/// (<c>continueOf</c>): every open window restarts those by itself, and an inline terminal has no tile to name.
/// </para>
///
/// <para>
/// A start is on disk before its process exists (the additive table <c>tile_starts</c> in <c>posts.db</c>), under the id the
/// process will have, and is taken back when nothing could be started. A start that nobody can say the outcome of is not
/// taken back: it stays as a process that is over (<see cref="Start.Unsure"/>). So a daemon that started since answers from it too: the
/// tile's command ran, or may have, and <see cref="Started.Instance"/> says under which daemon. A start that cannot be
/// written is refused. A spawn that names no tile (an older window) is recorded by the session it is started in, which a tile has to
/// itself (<see cref="Unnamed"/>). Both hold when the daemon before this one was a version that kept no such record.
/// </para>
///
/// <para>
/// An inline terminal has no tile. What is kept of it is the console it was started for (<see cref="InlineStart"/>), until its
/// window has recorded it on the desktop: a desktop that is shut down in between has nothing else that leads to it. It says
/// nothing about starting once, so it stands beside the claims and never answers one.
/// </para>
/// </summary>
internal sealed class TileStarts
{
    /// <summary>How many tiles are remembered whose process has ended; the oldest go first. One that runs is never forgotten.</summary>
    internal const int MaxEnded = 2048;

    /// <summary>What a request starts, and the process it takes the place of.</summary>
    internal sealed record Key(string Name, string? Replaces);

    /// <summary>What a tile was started as. <see cref="Argv"/> is a digest: a command line can hold a secret.</summary>
    internal sealed record Started(string ProcessId, string Argv, string? Replaced = null, bool Ended = false, int? ExitCode = null,
        long Seq = 0, string? Instance = null)
    {
        /// <summary>In an answer: it is not there, and no daemon saw it end. It went with the one that ran it.</summary>
        public bool Lost { get; init; }

        /// <summary>
        /// Every process of the tile before this one, newest first. Its row is only written while a window is open, so after
        /// several restarts it can still name any of them. On disk too: after a crash a terminal can still run, and the row can
        /// still name one from before it.
        /// </summary>
        public IReadOnlyList<string> Before { get; init; } = [];
    }

    /// <summary>How many of a tile's earlier processes are known. The oldest stays and the one after it goes: with no window open, the row names that one.</summary>
    internal const int MaxBefore = 256;

    /// <summary>One request's hold on its tiles, from before anything is started until it is known how that went.</summary>
    internal sealed class Start(TileStarts owner, IReadOnlyList<Key> keys, string argv)
    {
        private readonly TaskCompletionSource<Outcome> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal IReadOnlyList<Key> Keys => keys;
        internal string Argv => argv;
        internal Task<Outcome> Done => _done.Task;
        internal string? ProcessId { get; private set; }
        private string? _begunAs;
        private bool _mayHaveRun;

        /// <summary>What each tile was started as before this, for <see cref="Begin"/> to be taken back.</summary>
        internal List<(string Name, Started? Before)>? Begun { get; set; }

        /// <summary>Why it was refused, for a request that waited, when there is more to say than that it did not start.</summary>
        internal (string Reason, string? Why, string Message)? Refusal { get; set; }

        /// <summary>
        /// The program may run or not, and nobody can say which (<see cref="PtyHost.PtyHostSpawnUnsureException"/>). The tile
        /// keeps the process it was to have, as one that ended: no window starts it again by itself, and a user who has
        /// looked can. Who waited is told why.
        /// </summary>
        internal void Unsure(string message)
        {
            _mayHaveRun = true;
            Refusal = (PtyHost.PtyHostSpawnUnsureException.Reason, null, message);
        }

        /// <summary>
        /// The command is about to be started as this process. From here it may have run: a window that goes away no longer
        /// leaves the tile unstarted for another, and nor does a daemon. False when that could not be written; nothing may be
        /// started then.
        /// </summary>
        internal bool Begin(string processId)
        {
            _begunAs = processId;
            return owner.Record(this, processId);
        }

        /// <summary>The process is there.</summary>
        internal void StartedAs(string processId) => ProcessId = processId;

        /// <summary>It is known how the start went. Requests that waited go on.</summary>
        internal void Finish(bool abandoned)
        {
            var outcome = ProcessId is not null ? Outcome.Started : abandoned && Begun is null ? Outcome.Abandoned : Outcome.Failed;
            if (_mayHaveRun && Begun is not null) owner.Ended(_begunAs!, null);
            else if (ProcessId is null) owner.TakeBack(this);
            owner.Release(this);
            _done.TrySetResult(outcome);
        }
    }

    /// <summary>
    /// The start of an inline terminal for the console process <paramref name="console"/>, from the request until it is known how
    /// it went. Unlike a tile's, it is made also when its note cannot be written: this daemon knows it all the same.
    /// </summary>
    internal sealed class InlineStart(TileStarts owner, string console) : IDisposable
    {
        private string? _processId;
        private bool _kept;

        /// <summary>The terminal is about to be started as this process.</summary>
        internal void Begin(string processId) => owner.NoteInline(_processId = processId, console);

        /// <summary>The process is there, or nobody can say that it is not.</summary>
        internal void Keep() => _kept = true;

        public void Dispose() => owner.EndInlineStart(console, _kept ? null : _processId);
    }

    internal enum Outcome
    {
        Started,
        /// <summary>It did not start. Who waited is told: trying again is the user's decision, who may have cancelled it.</summary>
        Failed,
        /// <summary>Whoever asked went away before anything ran, or a respawn of the pane got nowhere: who waited looks again.</summary>
        Abandoned,
    }

    /// <summary>What a request may do: start (<see cref="Mine"/>), wait for another (<see cref="Other"/>), or take what there is (<see cref="Current"/>).</summary>
    internal readonly record struct Claim(Start? Mine, Start? Other, Started? Current);

    private readonly object _gate = new();
    private readonly object _file = new(); // taken before _gate, never under it
    private readonly HashSet<string> _owed = new(StringComparer.Ordinal);
    /// <summary>Oldest first. More than one only when a pane is respawned twice at once: a request to start a tile waits for all.</summary>
    private readonly Dictionary<string, List<Start>> _underWay = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Started> _started = new(StringComparer.Ordinal);
    /// <summary>How many inline terminals are being started for a console process.</summary>
    private readonly Dictionary<string, int> _inlineUnderWay = new(StringComparer.Ordinal);
    private long _seq;
    private int _waiting;

    /// <summary>
    /// The process a tile's desktop row names, for a tile this daemon has no start on record for: an older window names no
    /// tile when it starts one, and a restarted daemon has forgotten. Null when the desktop is kept elsewhere.
    /// </summary>
    internal Func<string, (string ProcessId, string? Instance)?>? RowProcess { get; set; }

    /// <summary>The tile whose row names a process: a pane's tile is made by the window, so no start here names it.</summary>
    internal Func<string, string?>? RowTile { get; set; }

    /// <summary>Whether a desktop of this daemon has a console process. One on another daemon's desktop is recorded and shut down there.</summary>
    internal Func<string, bool>? HasConsole { get; set; }

    /// <summary>This daemon, on what it starts.</summary>
    internal string Instance { get; set; } = SessionServer.InstanceId;

    /// <summary>Opens the file the record is kept in; null keeps it in memory.</summary>
    internal Func<SqliteConnection>? OpenFile { get; set; }

    /// <summary>Whether a process is there.</summary>
    internal Func<string, bool> IsLive { get; set; } = _ => false;

    /// <summary>Requests waiting for another's start (tests).</summary>
    internal int Waiting => Volatile.Read(ref _waiting);

    private const string TilePrefix = "tile:";
    private const string ContinuePrefix = "continues:";
    private const string InlinePrefix = "inline:";

    private static string InlineName(string processId, string console) => InlinePrefix + processId + ":" + console;

    /// <summary>What a request starts; empty for one that says neither, which always starts.</summary>
    internal static IReadOnlyList<Key> KeysOf(JsonRpcRequest request, string? continueOf, bool usePty)
    {
        // A pipes chat's restart is the user's press on that chat, and may be pressed again after one that failed.
        if (!usePty) return [];
        var keys = new List<Key>(2);
        if (request.GetStringParam("startOf") is { Length: > 0 and <= 128 } tile)
            keys.Add(new Key(TilePrefix + tile, request.GetStringParam("replaces") is { Length: > 0 } replaces ? replaces : null));
        if (continueOf is { Length: > 0 and <= 128 }) keys.Add(new Key(ContinuePrefix + continueOf, null));
        return keys;
    }

    /// <summary>A start that takes the place of this lost process is under way.</summary>
    internal bool IsContinuing(string processId) { lock (_gate) return _underWay.ContainsKey(ContinuePrefix + processId); }

    internal static string DigestOf(string? command, IEnumerable<string>? args) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { command ?? "" }.Concat(args ?? [])))));

    internal Claim Take(IReadOnlyList<Key> keys, string argv)
    {
        // Read before the lock: the row is another store's.
        var rows = keys.Select(k => k.Name.StartsWith(TilePrefix, StringComparison.Ordinal) ? RowProcess?.Invoke(k.Name[TilePrefix.Length..]) : null).ToArray();
        lock (_gate)
        {
            foreach (var key in keys)
                if (_underWay.TryGetValue(key.Name, out var others)) return new Claim(null, others[0], null);
            for (var i = 0; i < keys.Count; i++)
            {
                var current = CurrentOf(_started.GetValueOrDefault(keys[i].Name), rows[i], argv);
                if (current is null) continue;
                var live = IsLive(current.ProcessId);
                if (!live && current.ProcessId == keys[i].Replaces) continue;
                // What a restart does next when its program refused to run (`claude attach`, after a refused `--continue`)
                // continues the same terminal with another command: that is not the same start again.
                if (!live && keys[i].Name.StartsWith(ContinuePrefix, StringComparison.Ordinal) && current.Argv != argv) continue;
                return new Claim(null, null, live ? current : current with { Ended = true, Lost = !current.Ended });
            }
            var mine = new Start(this, keys, argv);
            Hold(mine);
            return new Claim(mine, null, null);
        }
    }

    /// <summary>
    /// What a tile runs as far as this daemon knows, for a desktop's shutdown: the process it was started as, also while its
    /// row still names the one before or none, and whether a start of it is under way.
    /// </summary>
    internal (string? ProcessId, bool UnderWay) Of(string tile)
    {
        var row = RowProcess?.Invoke(tile);
        lock (_gate)
            return (CurrentOf(_started.GetValueOrDefault(TilePrefix + tile), row, "")?.ProcessId, _underWay.ContainsKey(TilePrefix + tile));
    }

    /// <summary>The tile <paramref name="processId"/> was started as; null when no start of it is known.</summary>
    internal string? TileOf(string processId)
    {
        lock (_gate)
            return _started.FirstOrDefault(s => s.Value.ProcessId == processId && s.Key.StartsWith(TilePrefix, StringComparison.Ordinal)).Key?[TilePrefix.Length..];
    }

    /// <summary>
    /// What runs now for a terminal that was cut off, as far as this daemon knows: a restart of it
    /// (<c>continueOf</c>), or of that one, which its record on a desktop may not name yet.
    /// </summary>
    internal (string? ProcessId, bool UnderWay) ContinuedBy(string processId)
    {
        lock (_gate)
        {
            string? last = null;
            var seen = new HashSet<string>(StringComparer.Ordinal) { processId };
            while (_started.TryGetValue(ContinuePrefix + (last ?? processId), out var next) && seen.Add(next.ProcessId)) last = next.ProcessId;
            return (last, _underWay.ContainsKey(ContinuePrefix + (last ?? processId)));
        }
    }

    /// <summary>An inline terminal is asked for, for this console process; null for a request that names none, or one on no desktop here.</summary>
    internal InlineStart? StartingInline(string? console)
    {
        if (console is not { Length: > 0 and <= 128 } || HasConsole?.Invoke(console) == false) return null;
        lock (_gate) _inlineUnderWay[console] = _inlineUnderWay.GetValueOrDefault(console) + 1;
        return new InlineStart(this, console);
    }

    /// <summary>
    /// The inline terminals started for a console process that no window has recorded yet, for a desktop's shutdown, and whether
    /// one is being started.
    /// </summary>
    internal (IReadOnlyList<string> ProcessIds, bool UnderWay) InlineOf(string console)
    {
        lock (_gate)
            return ([.. _started.Where(s => s.Key == InlineName(s.Value.ProcessId, console)).OrderBy(s => s.Value.Seq).Select(s => s.Value.ProcessId)],
                _inlineUnderWay.ContainsKey(console));
    }

    /// <summary>
    /// A window recorded the terminal on a desktop: from now on its row says whose it is, also when that is taken away again.
    /// Written at once: the next daemon must not take it for one that was never recorded.
    /// </summary>
    internal void Recorded(string processId)
    {
        lock (_gate)
            if (!ForgetInline(processId)) return;
        Save();
    }

    private void NoteInline(string processId, string console)
    {
        lock (_gate) Set(InlineName(processId, console), new Started(processId, "", Seq: ++_seq, Instance: Instance));
        Save();
    }

    private void EndInlineStart(string console, string? neverStarted)
    {
        lock (_gate)
        {
            if (_inlineUnderWay[console] == 1) _inlineUnderWay.Remove(console);
            else _inlineUnderWay[console]--;
            if (neverStarted is null || !ForgetInline(neverStarted)) return;
        }
        Save();
    }

    /// <summary>Under <see cref="_gate"/>.</summary>
    private bool ForgetInline(string processId)
    {
        var prefix = InlineName(processId, "");
        var names = _started.Keys.Where(n => n.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        foreach (var name in names)
        {
            _started.Remove(name);
            _owed.Add(name);
        }
        return names.Count > 0;
    }

    /// <summary>
    /// A process is about to be started in the place of <paramref name="processId"/> without a request that names its tile
    /// (<c>pane.respawn</c>): the start is under way until <see cref="Start.Finish"/>, also beside another of the same tile
    /// (tests/Statewalk/models/pane-respawns.kdl). Null when no tile is known.
    /// </summary>
    internal Start? Replacing(string processId, string argv)
    {
        var row = RowTile?.Invoke(processId);
        lock (_gate)
        {
            var names = NamesOf(processId, row);
            if (names.Count == 0) return null;
            var mine = new Start(this, [.. names.Select(n => new Key(n, processId))], argv);
            Hold(mine);
            return mine;
        }
    }

    private List<string> NamesOf(string processId, string? rowTile)
    {
        var names = _started.Where(s => s.Value.ProcessId == processId && s.Key.StartsWith(TilePrefix, StringComparison.Ordinal)).Select(s => s.Key).ToList();
        if (rowTile is { Length: > 0 and <= 128 } && !names.Contains(TilePrefix + rowTile)) names.Add(TilePrefix + rowTile);
        return names;
    }

    /// <summary>
    /// A process was started in the place of another without a request that names its tile (<c>pane.respawn</c>): the tile the
    /// one was started as, or whose row names it, has the other from now on, before its row says so.
    /// </summary>
    internal void Replaced(string processId, string by, string argv)
    {
        var row = RowTile?.Invoke(processId);
        lock (_gate)
        {
            var names = NamesOf(processId, row);
            if (names.Count == 0) return;
            foreach (var name in names) Set(name, After(name, new Started(by, argv, processId, Seq: ++_seq, Instance: Instance)));
        }
        Save();
    }

    /// <summary>
    /// The row is written by the window, so it can be behind a start made here. It is ahead when it names neither this
    /// daemon's start nor what that took the place of: the tile was given another process since (a pane started again).
    /// </summary>
    private static Started? CurrentOf(Started? here, (string ProcessId, string? Instance)? row, string argv) =>
        row is null || (here is not null && (row.Value.ProcessId == here.ProcessId || row.Value.ProcessId == here.Replaced
            || here.Before.Contains(row.Value.ProcessId)))
            ? here : new Started(row.Value.ProcessId, argv, Instance: row.Value.Instance);

    internal async Task<Outcome> WaitAsync(Start other, CancellationToken ct)
    {
        Interlocked.Increment(ref _waiting);
        try { return await other.Done.WaitAsync(ct).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _waiting); }
    }

    private bool Record(Start start, string processId)
    {
        lock (_gate)
        {
            start.Begun = [.. start.Keys.Select(k => (k.Name, _started.GetValueOrDefault(k.Name)))];
            foreach (var key in start.Keys) Set(key.Name, After(key.Name, new Started(processId, start.Argv, key.Replaces, Seq: ++_seq, Instance: Instance)));
        }
        if (Save()) return true;
        TakeBack(start);
        return false;
    }

    /// <summary>Nothing was started. If the file does not take that, the next daemon says it may have been: the safe side.</summary>
    private void TakeBack(Start start)
    {
        lock (_gate)
        {
            if (start.Begun is not { } begun) return;
            start.Begun = null;
            foreach (var (name, before) in begun)
            {
                if (before is null) _started.Remove(name);
                else _started[name] = before;
                _owed.Add(name);
            }
        }
        Save();
    }

    /// <summary>
    /// A process whose start named no tile: an older window's, or one handed over by a daemon that kept no record. A tile has
    /// its session to itself, under its own id, so the first process of a session is what the tile of that id was started as.
    /// </summary>
    internal void Unnamed(string? sessionKey, string processId, string argv)
    {
        if (sessionKey is not { Length: > 0 and <= 128 }) return;
        lock (_gate)
        {
            if (_started.ContainsKey(TilePrefix + sessionKey)) return;
            Set(TilePrefix + sessionKey, new Started(processId, argv, Seq: ++_seq, Instance: Instance));
        }
        Save();
    }

    /// <summary><paramref name="started"/>, with the processes <paramref name="name"/> had before it.</summary>
    private Started After(string name, Started started)
    {
        if (started.Replaced is not { } replaced) return started;
        var before = _started.GetValueOrDefault(name) is { } last && last.ProcessId == replaced ? last.Before : [];
        return started with { Before = before.Count < MaxBefore ? [replaced, .. before] : [replaced, .. before.Take(MaxBefore - 2), before[^1]] };
    }

    private void Set(string name, Started started)
    {
        _started[name] = started;
        _owed.Add(name);
    }

    private void Hold(Start start)
    {
        foreach (var name in start.Keys.Select(k => k.Name).Distinct())
        {
            if (!_underWay.TryGetValue(name, out var held)) _underWay[name] = held = [];
            held.Add(start);
        }
    }

    private void Release(Start start)
    {
        lock (_gate)
            foreach (var key in start.Keys)
                if (_underWay.TryGetValue(key.Name, out var held) && held.Remove(start) && held.Count == 0) _underWay.Remove(key.Name);
    }

    /// <summary>The process is over. What it was the start of stays started.</summary>
    internal void Ended(string processId, int? exitCode)
    {
        lock (_gate)
        {
            var any = ForgetInline(processId);
            foreach (var name in _started.Where(s => s.Value.ProcessId == processId).Select(s => s.Key).ToList())
            {
                Set(name, _started[name] with { Ended = true, ExitCode = exitCode, Seq = ++_seq });
                any = true;
            }
            if (!any) return;
            // One read from the file can have gone with its daemon, which never saw it end.
            var ended = _started.Where(s => s.Value.Ended || !IsLive(s.Value.ProcessId)).ToList();
            foreach (var (name, _) in ended.OrderBy(s => s.Value.Seq).Take(ended.Count - MaxEnded))
            {
                _started.Remove(name);
                _owed.Add(name);
            }
        }
        Save();
    }

    /// <summary>What the daemon before this one recorded. What this one knows by itself stands.</summary>
    internal void Load()
    {
        if (OpenFile is null) return;
        try
        {
            var read = new List<(string Name, Started Started)>();
            lock (_file)
            {
                using var db = OpenFile();
                CreateTable(db);
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT name, process, argv, replaced, ended, exit_code, instance, earlier FROM tile_starts ORDER BY seq";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    read.Add((r.GetString(0), new Started(r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                        r.GetInt64(4) != 0, r.IsDBNull(5) ? null : r.GetInt32(5), Instance: r.IsDBNull(6) ? null : r.GetString(6))
                        { Before = r.IsDBNull(7) ? [] : JsonSerializer.Deserialize<List<string>>(r.GetString(7)) ?? [] }));
            }
            lock (_gate)
                foreach (var (name, started) in read) _started.TryAdd(name, started with { Seq = ++_seq });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ServerLog.Log($"tile starts: could not be read ({ex.GetType().Name}); a tile started before this server started is known by its desktop row only");
        }
    }

    /// <summary>Writes what is owed. False: the file did not take it. It stays owed, and memory is what this daemon goes by.</summary>
    private bool Save()
    {
        if (OpenFile is null) return true;
        lock (_file)
        {
            List<(string Name, Started? Started)> owed;
            lock (_gate)
            {
                owed = [.. _owed.Select(n => (n, _started.GetValueOrDefault(n)))];
                _owed.Clear();
            }
            if (owed.Count == 0) return true;
            try
            {
                using var db = OpenFile();
                CreateTable(db);
                using (var sync = db.CreateCommand()) { sync.CommandText = "PRAGMA synchronous = FULL"; sync.ExecuteNonQuery(); }
                using var tx = db.BeginTransaction();
                foreach (var (name, started) in owed)
                {
                    using var cmd = db.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.Parameters.AddWithValue("$n", name);
                    cmd.CommandText = "DELETE FROM tile_starts WHERE name = $n";
                    if (started is not null)
                    {
                        cmd.CommandText = """
                            INSERT OR REPLACE INTO tile_starts(name, process, argv, replaced, ended, exit_code, instance, earlier, seq)
                            VALUES ($n, $p, $a, $r, $e, $x, $i, $b, (SELECT COALESCE(MAX(seq), 0) + 1 FROM tile_starts))
                            """;
                        cmd.Parameters.AddWithValue("$p", started.ProcessId);
                        cmd.Parameters.AddWithValue("$a", started.Argv);
                        cmd.Parameters.AddWithValue("$r", (object?)started.Replaced ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("$e", started.Ended ? 1 : 0);
                        cmd.Parameters.AddWithValue("$x", (object?)started.ExitCode ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("$i", (object?)started.Instance ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("$b", started.Before.Count > 0 ? JsonSerializer.Serialize(started.Before) : DBNull.Value);
                    }
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                lock (_gate) foreach (var (name, _) in owed) _owed.Add(name);
                ServerLog.Log($"tile starts: {owed.Count} not saved ({ex.GetType().Name}); tried again with the next one");
                return false;
            }
        }
    }

    private static void CreateTable(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS tile_starts(name TEXT PRIMARY KEY, process TEXT NOT NULL, argv TEXT NOT NULL,
              replaced TEXT, ended INTEGER NOT NULL DEFAULT 0, exit_code INTEGER, instance TEXT, seq INTEGER NOT NULL);
            SELECT COUNT(*) FROM pragma_table_info('tile_starts') WHERE name = 'earlier';
            """;
        if ((long)cmd.ExecuteScalar()! > 0) return;
        // An older build that writes a row leaves this empty in it, so it never speaks for another process.
        cmd.CommandText = "ALTER TABLE tile_starts ADD COLUMN earlier TEXT";
        cmd.ExecuteNonQuery();
    }

    /// <summary>For the successor of a live upgrade, oldest first.</summary>
    internal List<LiveUpgrade.HandedStart> Export()
    {
        lock (_gate)
            return _started.OrderBy(s => s.Value.Seq)
                .Select(s => new LiveUpgrade.HandedStart(s.Key, s.Value.ProcessId, s.Value.Argv, s.Value.Replaced, s.Value.Ended, s.Value.ExitCode, s.Value.Instance,
                    s.Value.Before.Count > 0 ? s.Value.Before : null)).ToList();
    }

    internal void Import(IEnumerable<LiveUpgrade.HandedStart>? handed)
    {
        lock (_gate)
            foreach (var h in handed ?? [])
                Set(h.Name, new Started(h.ProcessId, h.Argv, h.Replaced, h.Ended, h.ExitCode, ++_seq, h.Instance) { Before = h.Before ?? [] });
    }
}
