using System.Text.Json;
using BeagleTerm.Capabilities;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// The user's goals on this host, which pieces they put under them, and what agents suggested: <c>goals.db</c> beside
/// <c>work.db</c>. The file is the only copy. Every change is read, decided and written in one transaction, so it is saved or it
/// was not made (<see cref="Refusal"/>), and two daemons of a live upgrade never answer from an older state.
/// <para>
/// These are the user's own words: nothing goes by age or size. A limit refuses what is new, and only versions that already
/// lost against another host's are dropped, beyond <see cref="MaxVersions"/> of a goal.
/// </para>
/// </summary>
internal sealed class GoalStore
{
    internal const int SchemaVersion = 1;

    internal sealed record Limits(int Goals = 1000, int GoalRecords = 10_000, int Links = 20_000, int Open = 200, int OpenOfTerminal = 20, int Suggestions = 5000);
    internal const int MaxVersions = 20;
    /// <summary>How many records a call takes, and how many a page has: a page goes to another host as it is.</summary>
    internal const int MaxMerge = 200;

    /// <summary>A change that was not made, and why in words for the user.</summary>
    internal sealed class Refusal(string reason, string text, Goal? goal = null) : Exception(text)
    {
        public string Reason { get; } = reason;
        public Goal? Goal { get; } = goal;
    }

    /// <summary>A suggestion as it is kept: a refused one stays, so that it is not made again.</summary>
    internal sealed record Kept(GoalSuggestion Suggestion, bool Refused = false, string? Now = null);

    /// <summary>An item was seen to work on a branch.</summary>
    internal readonly record struct Move(string Project, string Item, string Branch);

    /// <summary>What an answer needs: every goal by id, every link, the open suggestions.</summary>
    internal sealed record Held(string State, string? Text, IReadOnlyDictionary<string, Goal> Goals, IReadOnlyList<GoalLink> Links, IReadOnlyList<Kept> Suggestions)
    {
        public static readonly Held Nothing = new(GoalStoreStates.Ok, null, new Dictionary<string, Goal>(), [], []);
    }

    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly Limits _limits;
    private readonly Lock _lock = new();
    private bool _prepared;

    /// <param name="path">The database; null: this host keeps no goals.</param>
    public GoalStore(string? path, TimeProvider? time = null, Limits? limits = null)
    {
        _path = path;
        _time = time ?? TimeProvider.System;
        _limits = limits ?? new Limits();
    }

    private long Now => _time.GetUtcNow().ToUnixTimeMilliseconds();

    // ---- reads ---------------------------------------------------------------------------------------------------

    public Held Read()
    {
        if (_path is null) return Held.Nothing;
        try
        {
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: true);
            var goals = Rows<Goal>(db, "SELECT json FROM goals").ToDictionary(g => g.Id, StringComparer.Ordinal);
            var open = Rows<Kept>(db, "SELECT json FROM suggestions WHERE refused = 0 ORDER BY at, id")
                .Where(s => s.Suggestion.GoalId is not { } id || goals.GetValueOrDefault(id) is { Deleted: false }).ToList();
            return new Held(GoalStoreStates.Ok, null, goals, Rows<GoalLink>(db, "SELECT json FROM links ORDER BY project, piece"), open);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var refused = Say(ex, "read");
            return Held.Nothing with { State = refused.Reason == GoalRefusals.Newer ? GoalStoreStates.Newer : GoalStoreStates.Unavailable, Text = refused.Message };
        }
    }

    /// <summary>Everything, deleted goals and removed links too, in a fixed order from after <paramref name="after"/> on.</summary>
    public GoalRecordsResponse Records(string? after)
    {
        var (kind, first, second) = after?.Split('\n') switch
        {
            null => ("goal", "", ""),
            ["goal", var id] => ("goal", id, ""),
            ["link", var project, var piece] => ("link", project, piece),
            _ => throw new Refusal(GoalRefusals.BadRequest, "'after' is not from an earlier answer"),
        };
        return Reading(db =>
        {
            var goals = kind == "goal" ? Rows<Goal>(db, "SELECT json FROM goals WHERE id > $a ORDER BY id LIMIT $n", ("$a", first), ("$n", MaxMerge)) : [];
            if (goals.Count == MaxMerge) return new GoalRecordsResponse(goals, [], "goal\n" + goals[^1].Id);
            var (project, piece) = kind == "link" ? (first, second) : ("", "");
            var links = Rows<GoalLink>(db, "SELECT json FROM links WHERE (project, piece) > ($p, $i) ORDER BY project, piece LIMIT $n",
                ("$p", project), ("$i", piece), ("$n", MaxMerge - goals.Count));
            return new GoalRecordsResponse(goals, links, goals.Count + links.Count == MaxMerge && links.Count > 0 ? $"link\n{links[^1].Project}\n{links[^1].Piece}" : null);
        });
    }

    public GoalHistoryResponse History(string id) => Reading(db => new GoalHistoryResponse(MaxVersions,
        Rows<Goal>(db, "SELECT json FROM versions WHERE id = $id ORDER BY seq DESC", ("$id", id))));

    // ---- the user's changes --------------------------------------------------------------------------------------

    public GoalChange Create(string title, string? dueOn) => Writing(db => new GoalChange([Add(db, title, dueOn)], []));

    /// <param name="change">Gets the goal as it is and returns what it is to be; the version is counted here.</param>
    public GoalChange Edit(string id, long revision, Func<Goal, Goal> change) => Writing(db =>
    {
        var goal = Living(db, id);
        AtRevision(goal, revision);
        var to = change(goal);
        return new GoalChange([to == goal ? goal : Put(db, Next(to, goal))], []);
    });

    public GoalChange Delete(string id, long revision) => Writing(db =>
    {
        var goal = Known(db, id);
        if (goal.Deleted) return new GoalChange([goal], []);
        AtRevision(goal, revision);
        return new GoalChange([Put(db, Next(goal with { Deleted = true }, goal))], []);
    });

    public GoalChange Restore(string id, long revision) => Writing(db =>
    {
        var goal = Known(db, id);
        if (!goal.Deleted) return new GoalChange([goal], []);
        AtRevision(goal, revision);
        RoomForGoal(db);
        return new GoalChange([Put(db, Next(goal with { Deleted = false }, goal))], []);
    });

    /// <param name="goalId">Null takes the piece off its goal.</param>
    /// <param name="now">Where the work is, when the piece is named by something that may end before it.</param>
    public GoalChange Link(string? goalId, string project, string piece, string? now = null) => Writing(db =>
    {
        if (goalId is not null) Living(db, goalId);
        return new GoalChange([], [Choose(db, goalId, project, piece, now)]);
    });

    /// <summary>
    /// Takes in what another host has. Each record is judged by itself; one that a limit keeps out is named and the others are saved.
    /// </summary>
    public GoalMergeResponse Merge(IReadOnlyList<Goal> goals, IReadOnlyList<GoalLink> links) => Writing(db =>
    {
        List<GoalNotMerged> refused = [];
        List<Goal> goalsNow = [];
        List<GoalLink> linksNow = [];
        foreach (var theirs in goals)
        {
            var mine = Find(db, theirs.Id);
            var holds = mine is null ? theirs : GoalRules.Newer(mine, theirs);
            if (holds != mine)
            {
                try
                {
                    if (mine is null) RoomForGoalRecord(db);
                    if (mine is not { Deleted: false } && !holds.Deleted) RoomForGoal(db);
                }
                catch (Refusal full)
                {
                    refused.Add(new(theirs.Id, full.Reason, full.Message));
                    if (mine is not null) goalsNow.Add(mine);
                    continue;
                }
                if (mine is not null) KeepVersion(db, mine);
                Put(db, holds);
            }
            goalsNow.Add(holds);
        }
        foreach (var theirs in links)
        {
            var mine = FindLink(db, theirs.Project, theirs.Piece);
            var holds = mine is null ? theirs : GoalRules.Newer(mine, theirs);
            if (holds != mine)
            {
                try { if (mine is null) RoomForLink(db); }
                catch (Refusal full)
                {
                    refused.Add(new($"{theirs.Project} {theirs.Piece}", full.Reason, full.Message));
                    continue;
                }
                Put(db, holds);
            }
            linksNow.Add(holds);
        }
        return new GoalMergeResponse(goalsNow, linksNow, refused);
    });

    // ---- suggestions ---------------------------------------------------------------------------------------------

    /// <param name="names">Everything the piece may have been recorded by (<see cref="GoalRules.NamesOf"/>).</param>
    /// <param name="goal">A goal's id, or null for <paramref name="title"/>.</param>
    /// <param name="under">The goal the piece is under now.</param>
    /// <param name="where">As for a link.</param>
    public GoalSuggestion Suggest(string project, string piece, IReadOnlySet<string> names, string? goal, string? title, string? under, GoalSuggester from, string? where = null) => Writing(db =>
    {
        // A title that is a goal's already means that goal.
        var named = goal is not null ? Living(db, goal)
            : Rows<Goal>(db, "SELECT json FROM goals").Where(g => !g.Deleted && string.Equals(g.Title, title, StringComparison.OrdinalIgnoreCase))
                .OrderBy(g => g.State == GoalStates.Open ? 0 : 1).ThenBy(g => g.CreatedAt).ThenBy(g => g.Id, StringComparer.Ordinal).FirstOrDefault();
        if (named is not null && named.Id == under) throw new Refusal(GoalRefusals.AlreadyLinked, "It is under that goal already");
        var kept = Rows<Kept>(db, "SELECT json FROM suggestions");
        foreach (var k in kept)
        {
            var s = k.Suggestion;
            if (s.Project != project || !(names.Contains(s.Piece) || (k.Now is { } now && names.Contains(now)))) continue;
            if (named is not null ? s.GoalId != named.Id && !(s.GoalId is null && SameTitle(s.Title, named.Title)) : s.GoalId is not null || !SameTitle(s.Title, title!)) continue;
            if (k.Refused) throw new Refusal(GoalRefusals.RefusedBefore, "The user refused that for this piece of work; do not suggest it again");
            return s;
        }
        // Those for a deleted goal are not shown, so they are in nobody's way.
        var open = kept.Where(k => !k.Refused && (k.Suggestion.GoalId is not { } id || Find(db, id) is { Deleted: false })).ToList();
        if (open.Count >= _limits.Open) throw Full($"{_limits.Open} suggestions wait for the user already");
        if (open.Count(k => k.Suggestion.From.ProcessId == from.ProcessId) >= _limits.OpenOfTerminal)
            throw Full($"{_limits.OpenOfTerminal} suggestions from this terminal wait for the user already");
        if (kept.Count >= _limits.Suggestions) throw Full($"This host keeps {_limits.Suggestions} suggestions, those the user refused among them");
        var made = new GoalSuggestion("suggestion_" + Guid.NewGuid().ToString("N"), project, piece, named?.Id, named?.Title ?? title!, from, Now);
        Put(db, new Kept(made, Now: where));
        return made;
    });

    /// <summary>Does what was suggested: makes the goal where there is none, and puts the piece under it.</summary>
    public GoalChange Take(string id) => Writing(db =>
    {
        var kept = Suggested(db, id);
        var s = kept.Suggestion;
        List<Goal> made = [];
        var goal = s.GoalId;
        if (goal is not null) Living(db, goal);
        else
        {
            // The user may have made it since, or taken the same title for another piece.
            goal = Rows<Goal>(db, "SELECT json FROM goals").Where(g => g is { Deleted: false, State: GoalStates.Open } && SameTitle(g.Title, s.Title))
                .OrderBy(g => g.CreatedAt).ThenBy(g => g.Id, StringComparer.Ordinal).FirstOrDefault()?.Id;
            if (goal is null)
            {
                made.Add(Add(db, s.Title, null));
                goal = made[0].Id;
            }
        }
        // Where its item went, if it did: the item may be gone from the backlog by now.
        var link = Choose(db, goal, s.Project, s.Piece, kept.Now);
        Exec(db, "DELETE FROM suggestions WHERE id = $id", ("$id", id));
        return new GoalChange(made, [link]);
    });

    public void Refuse(string id) => Writing(db =>
    {
        Put(db, Suggested(db, id) with { Refused = true });
        return true;
    });

    /// <summary>
    /// Notes the branches that items were seen to work on, so that a goal stays with the work when its item is cleared from the
    /// backlog. No change of the user's: it raises no revision, and one that is not saved is seen again at the next ask.
    /// </summary>
    public void Moved(IReadOnlyList<Move> moves)
    {
        if (moves.Count == 0) return;
        try
        {
            Writing(db =>
            {
                foreach (var move in moves)
                {
                    if (FindLink(db, move.Project, move.Item) is { } link && link.Now != move.Branch) Put(db, link with { Now = move.Branch, NowAt = Now });
                    foreach (var s in Rows<Kept>(db, "SELECT json FROM suggestions WHERE project = $p AND piece = $i", ("$p", move.Project), ("$i", move.Item)))
                        if (s.Now != move.Branch) Put(db, s with { Now = move.Branch });
                }
                return true;
            }, busyMs: 250);
        }
        catch (Refusal) { /* logged where it failed */ }
    }

    // ---- steps, each inside a transaction ------------------------------------------------------------------------

    private static bool SameTitle(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static Refusal Full(string text) => new(GoalRefusals.Full, text);

    private Goal Add(SqliteConnection db, string title, string? dueOn)
    {
        RoomForGoalRecord(db);
        RoomForGoal(db);
        var now = Now;
        return Put(db, new Goal("goal_" + Guid.NewGuid().ToString("N"), title, GoalStates.Open, 1, now, now, dueOn));
    }

    /// <summary>Later than every choice that is known for this piece, so that it holds over them whatever the clock did.</summary>
    private GoalLink Choose(SqliteConnection db, string? goalId, string project, string piece, string? now)
    {
        var known = Rows<GoalLink>(db, "SELECT json FROM links WHERE project = $p", ("$p", project)).Where(l => l.Piece == piece || l.Now == piece).ToList();
        var mine = known.FirstOrDefault(l => l.Piece == piece);
        if (known.Count > 0 && GoalRules.Last(known) is { } last && last.GoalId == goalId) return last;
        if (mine is null) RoomForLink(db);
        var at = Math.Max(Now, known.Count == 0 ? 0 : known.Max(l => l.ChangedAt) + 1);
        var link = new GoalLink(project, piece, goalId, (mine?.Revision ?? 0) + 1, at, mine?.Now, mine?.NowAt);
        return Put(db, now is null || now == link.Now ? link : link with { Now = now, NowAt = Now });
    }

    private Goal Next(Goal to, Goal from) => to with { Revision = from.Revision + 1, ChangedAt = Math.Max(Now, from.ChangedAt) };

    private static void AtRevision(Goal goal, long revision)
    {
        if (goal.Revision != revision) throw new Refusal(GoalRefusals.Changed, "The goal was changed meanwhile", goal);
    }

    private static Goal Known(SqliteConnection db, string id) => Find(db, id) ?? throw new Refusal(GoalRefusals.NotFound, "No such goal on this host");

    private static Goal Living(SqliteConnection db, string id) =>
        Known(db, id) is { Deleted: false } goal ? goal : throw new Refusal(GoalRefusals.Deleted, "That goal was deleted", Find(db, id));

    private static Kept Suggested(SqliteConnection db, string id) =>
        Rows<Kept>(db, "SELECT json FROM suggestions WHERE id = $id AND refused = 0", ("$id", id)) is [var kept] ? kept
            : throw new Refusal(GoalRefusals.NotFound, "That suggestion is not open any more");

    private static Goal? Find(SqliteConnection db, string id) => Rows<Goal>(db, "SELECT json FROM goals WHERE id = $id", ("$id", id)).FirstOrDefault();

    private static GoalLink? FindLink(SqliteConnection db, string project, string piece) =>
        Rows<GoalLink>(db, "SELECT json FROM links WHERE project = $p AND piece = $i", ("$p", project), ("$i", piece)).FirstOrDefault();

    private void RoomForGoal(SqliteConnection db)
    {
        if (Count(db, "SELECT COUNT(*) FROM goals WHERE deleted = 0") >= _limits.Goals) throw Full($"This host keeps {_limits.Goals} goals; delete one first");
    }

    private void RoomForGoalRecord(SqliteConnection db)
    {
        if (Count(db, "SELECT COUNT(*) FROM goals") >= _limits.GoalRecords) throw Full($"This host keeps {_limits.GoalRecords} goals, deleted ones among them");
    }

    private void RoomForLink(SqliteConnection db)
    {
        if (Count(db, "SELECT COUNT(*) FROM links") >= _limits.Links) throw Full($"This host keeps the goals of {_limits.Links} pieces of work");
    }

    private static Goal Put(SqliteConnection db, Goal goal)
    {
        Exec(db, "INSERT INTO goals(id, deleted, json) VALUES ($id, $d, $j) ON CONFLICT(id) DO UPDATE SET deleted = excluded.deleted, json = excluded.json",
            ("$id", goal.Id), ("$d", goal.Deleted ? 1 : 0), ("$j", JsonSerializer.Serialize(goal)));
        return goal;
    }

    private static GoalLink Put(SqliteConnection db, GoalLink link)
    {
        Exec(db, "INSERT INTO links(project, piece, json) VALUES ($p, $i, $j) ON CONFLICT(project, piece) DO UPDATE SET json = excluded.json",
            ("$p", link.Project), ("$i", link.Piece), ("$j", JsonSerializer.Serialize(link)));
        return link;
    }

    private static void Put(SqliteConnection db, Kept kept) =>
        Exec(db, "INSERT INTO suggestions(id, project, piece, refused, at, json) VALUES ($id, $p, $i, $r, $at, $j) " +
            "ON CONFLICT(id) DO UPDATE SET refused = excluded.refused, json = excluded.json",
            ("$id", kept.Suggestion.Id), ("$p", kept.Suggestion.Project), ("$i", kept.Suggestion.Piece), ("$r", kept.Refused ? 1 : 0),
            ("$at", kept.Suggestion.At), ("$j", JsonSerializer.Serialize(kept)));

    private static void KeepVersion(SqliteConnection db, Goal lost)
    {
        Exec(db, "INSERT INTO versions(id, json) VALUES ($id, $j)", ("$id", lost.Id), ("$j", JsonSerializer.Serialize(lost)));
        Exec(db, "DELETE FROM versions WHERE id = $id AND seq NOT IN (SELECT seq FROM versions WHERE id = $id ORDER BY seq DESC LIMIT $n)",
            ("$id", lost.Id), ("$n", MaxVersions));
    }

    // ---- the file ------------------------------------------------------------------------------------------------

    private T Reading<T>(Func<SqliteConnection, T> read)
    {
        try
        {
            using var db = Open();
            return read(db);
        }
        catch (Exception ex) when (ex is not Refusal and not OperationCanceledException) { throw Say(ex, "read"); }
    }

    private T Writing<T>(Func<SqliteConnection, T> change, int busyMs = 5000)
    {
        try
        {
            using var db = Open(busyMs);
            Exec(db, "BEGIN IMMEDIATE");
            try
            {
                var result = change(db);
                Exec(db, "COMMIT");
                return result;
            }
            catch
            {
                try { Exec(db, "ROLLBACK"); } catch (SqliteException) { /* already rolled back */ }
                throw;
            }
        }
        catch (Exception ex) when (ex is not Refusal and not OperationCanceledException) { throw Say(ex, "saved"); }
    }

    private static Refusal Say(Exception ex, string what)
    {
        if (ex is Refusal already) return already;
        ServerLog.Log($"goals: not {what} ({ex.GetType().Name}: {ex.Message})");
        return new Refusal(GoalRefusals.NotSaved, what == "read" ? "This host cannot read its goals now" : "This host could not save it; nothing was changed");
    }

    private SqliteConnection Open(int busyMs = 5000)
    {
        if (_path is null) throw new Refusal(GoalRefusals.NotSaved, "This host keeps no goals");
        lock (_lock)
        {
            if (!_prepared)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                using var first = Connect(SqliteOpenMode.ReadWriteCreate, busyMs);
                if (Count(first, "PRAGMA user_version") > SchemaVersion) throw Newer();
                Exec(first, "PRAGMA journal_mode = WAL");
                Exec(first, "BEGIN IMMEDIATE");
                Exec(first, "CREATE TABLE IF NOT EXISTS goals(id TEXT PRIMARY KEY, deleted INTEGER NOT NULL, json TEXT NOT NULL)");
                Exec(first, "CREATE TABLE IF NOT EXISTS links(project TEXT NOT NULL, piece TEXT NOT NULL, json TEXT NOT NULL, PRIMARY KEY(project, piece))");
                Exec(first, "CREATE TABLE IF NOT EXISTS suggestions(id TEXT PRIMARY KEY, project TEXT NOT NULL, piece TEXT NOT NULL, refused INTEGER NOT NULL, at INTEGER NOT NULL, json TEXT NOT NULL)");
                Exec(first, "CREATE TABLE IF NOT EXISTS versions(seq INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL, json TEXT NOT NULL)");
                Exec(first, "CREATE INDEX IF NOT EXISTS versions_of ON versions(id, seq)");
                Exec(first, $"PRAGMA user_version = {SchemaVersion}");
                Exec(first, "COMMIT");
                _prepared = true;
            }
        }
        // From here on a file that is missing is a fault to be said, never an empty list of goals.
        var db = Connect(SqliteOpenMode.ReadWrite, busyMs);
        try
        {
            // A newer build may have taken the file over since (a live upgrade).
            return Count(db, "PRAGMA user_version") > SchemaVersion ? throw Newer() : db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static Refusal Newer() => new(GoalRefusals.Newer, "This host's goals were written by a newer BeagleTerm; update this one to see and change them");

    private SqliteConnection Connect(SqliteOpenMode mode, int busyMs)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Mode = mode, Pooling = false }.ToString());
        try
        {
            db.Open();
            Exec(db, $"PRAGMA busy_timeout = {busyMs}");
            Exec(db, "PRAGMA synchronous = FULL");
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static SqliteCommand Command(SqliteConnection db, string sql, (string Name, object Value)[] with)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in with) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private static void Exec(SqliteConnection db, string sql, params (string Name, object Value)[] with)
    {
        using var cmd = Command(db, sql, with);
        cmd.ExecuteNonQuery();
    }

    private static long Count(SqliteConnection db, string sql)
    {
        using var cmd = Command(db, sql, []);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>A row this build cannot read fails the call: to pass over it would show the user less than there is, and write over it.</summary>
    private static List<T> Rows<T>(SqliteConnection db, string sql, params (string Name, object Value)[] with) where T : class
    {
        using var cmd = Command(db, sql, with);
        using var r = cmd.ExecuteReader();
        List<T> rows = [];
        while (r.Read()) rows.Add(JsonSerializer.Deserialize<T>(r.GetString(0)) ?? throw new JsonException("a row is empty"));
        return rows;
    }
}
