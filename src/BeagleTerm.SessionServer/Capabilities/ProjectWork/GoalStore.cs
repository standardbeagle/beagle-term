using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.Capabilities;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// The user's goals on this host, which pieces they put under them, and what agents suggested: <c>goals.db</c> beside
/// <c>work.db</c>. The file is the only copy. Every change is read, decided and written in one transaction, so it is saved or it
/// was not made (<see cref="Refusal"/>), and two daemons of a live upgrade never answer from an older state.
/// <para>
/// These are the user's own words: nothing goes by age or size. A limit refuses what is new. Dropped is only what a merge replaced
/// (<see cref="GoalRules.IsLost"/>), beyond <see cref="MaxVersions"/> of a goal and of the link of a piece, and the suggestion
/// that was refused longest ago, or after those one whose work is gone, where there is no room for a new one.
/// </para>
/// </summary>
internal sealed class GoalStore
{
    internal const int SchemaVersion = 1;

    internal sealed record Limits(int Goals = 1000, int GoalRecords = 10_000, int Links = 20_000, int Open = 200, int OpenOfTerminal = 20, int Suggestions = 5000, int Corrections = 5000);
    internal const int MaxVersions = 20;
    /// <summary>How many records a call takes, and how many a page has: a page goes to another host as it is.</summary>
    internal const int MaxMerge = 200;

    /// <summary>A change that was not made, and why in words for the user.</summary>
    internal sealed class Refusal(string reason, string text, Goal? goal = null, GoalLink? link = null) : Exception(text)
    {
        public string Reason { get; } = reason;
        public Goal? Goal { get; } = goal;
        public GoalLink? Link { get; } = link;
    }

    /// <summary>A suggestion as it is kept: a refused one stays, so that it is not made again.</summary>
    internal sealed record Kept(GoalSuggestion Suggestion, bool Refused = false, string? Now = null, long? RefusedAt = null)
    {
        [JsonExtensionData] public UnknownFields? More { get; init; }
    }

    /// <summary>The choice the user saw for a piece when they made another (<see cref="WorkPiece.GoalChoice"/>); null: none.</summary>
    internal readonly record struct Seen(string? Choice);

    /// <summary>An item was seen to work on a branch.</summary>
    internal readonly record struct Move(string Project, string Item, string Branch);

    /// <summary>What an answer needs: every goal by id, every link, the open suggestions.</summary>
    internal sealed record Held(string State, string? Text, IReadOnlyDictionary<string, Goal> Goals, IReadOnlyList<GoalLink> Links, IReadOnlyList<Kept> Suggestions)
    {
        public static readonly Held Nothing = new(GoalStoreStates.Ok, null, new Dictionary<string, Goal>(), [], []);
        /// <summary>What the user corrected about which work belongs together.</summary>
        public IReadOnlyList<WorkCorrection> Corrections { get; init; } = [];
    }

    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly Limits _limits;
    private readonly Lock _lock = new();
    private bool _prepared;

    /// <summary>For tests: runs before each transaction, where another daemon may write.</summary>
    internal Action? BeforeBegin { get; init; }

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
            return InOne(db, "BEGIN", () =>
            {
                var goals = Rows<Goal>(db, "SELECT json FROM goals").ToDictionary(g => g.Id, StringComparer.Ordinal);
                var open = Rows<Kept>(db, "SELECT json FROM suggestions WHERE refused = 0 ORDER BY at, id")
                    .Where(s => s.Suggestion.GoalId is not { } id || goals.GetValueOrDefault(id) is { Deleted: false })
                    // The user may have renamed the goal since.
                    .Select(s => s.Suggestion.GoalId is { } id ? s with { Suggestion = s.Suggestion with { Title = goals[id].Title } } : s).ToList();
                return new Held(GoalStoreStates.Ok, null, goals, Rows<GoalLink>(db, "SELECT json FROM links ORDER BY project, piece"), open)
                {
                    Corrections = Rows<WorkCorrection>(db, "SELECT json FROM corrections ORDER BY project, part, piece"),
                };
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var refused = Say(ex, "read");
            return Held.Nothing with { State = refused.Reason == GoalRefusals.Newer ? GoalStoreStates.Newer : GoalStoreStates.Unavailable, Text = refused.Message };
        }
    }

    /// <summary>The projects with a piece under a goal; null when that can't be read now.</summary>
    public IReadOnlyList<string>? LinkedProjects()
    {
        if (Read() is not { State: GoalStoreStates.Ok } held) return null;
        var records = held.Links.Select(l => (l.Project, l.Piece)).ToHashSet();
        return [.. held.Links.Where(l => l.GoalId is { } id && held.Goals.GetValueOrDefault(id) is { Deleted: false } && !IsAlong(l, records))
            .Select(l => l.Project).Distinct(StringComparer.Ordinal)];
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
        Rows<Goal>(db, "SELECT json FROM versions WHERE id = $id ORDER BY seq DESC", ("$id", id)), []));

    public GoalHistoryResponse History(string project, string piece) => Reading(db => new GoalHistoryResponse(MaxVersions, [],
        Rows<GoalLink>(db, "SELECT json FROM link_versions WHERE project = $p AND piece = $i ORDER BY seq DESC", ("$p", project), ("$i", piece))));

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
    /// <param name="at">The project's work now, as the user sees it.</param>
    /// <param name="seen">Null: not asked.</param>
    /// <returns>No link where the piece was under no goal and is to be under none.</returns>
    public GoalChange Link(string? goalId, string project, string piece, string? now = null, GoalRules.Places? at = null, Seen? seen = null) => Writing(db =>
    {
        var goal = goalId is null ? null : Living(db, goalId);
        return new GoalChange([], Choose(db, goal, project, piece, now, at ?? GoalRules.Places.None, seen));
    });

    /// <summary>
    /// Takes in what another host has. Each record is judged by itself; one that a limit or its time keeps out is named and the others are saved.
    /// </summary>
    public GoalMergeResponse Merge(IReadOnlyList<Goal> goals, IReadOnlyList<GoalLink> links) => Writing(db =>
    {
        List<GoalNotMerged> refused = [];
        List<Goal> goalsNow = [];
        List<GoalLink> linksNow = [];
        const string ahead = "Its time is far in the future by this host's clock; the clock of this host or of the one it was changed on is wrong";
        foreach (var theirs in goals)
        {
            if (GoalRules.IsAhead(theirs, Now))
            {
                refused.Add(new(theirs.Id, GoalRefusals.BadRequest, ahead));
                continue;
            }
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
                    // Not among those it has now either: what is here did not win, it only stays.
                    refused.Add(new(theirs.Id, full.Reason, full.Message));
                    continue;
                }
                if (mine is not null && GoalRules.IsLost(mine.Version, holds.Version, holds.Past)) KeepVersion(db, mine);
                Put(db, holds);
            }
            goalsNow.Add(holds);
        }
        foreach (var theirs in links)
        {
            if (GoalRules.IsAhead(theirs, Now))
            {
                refused.Add(new($"{theirs.Project} {theirs.Piece}", GoalRefusals.BadRequest, ahead));
                continue;
            }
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
                if (mine is not null && GoalRules.IsLost(mine.Version, holds.Version, holds.Past)) KeepVersion(db, mine);
                Put(db, holds);
            }
            linksNow.Add(holds);
        }
        return new GoalMergeResponse(goalsNow, linksNow, refused);
    });

    // ---- what belongs to a piece ----------------------------------------------------------------------------------

    /// <param name="belongs">Null takes the user's word back.</param>
    /// <param name="seen">The version of the correction that was shown for the part; for a task, and to take the word back, of the one about this piece.</param>
    /// <param name="again">With <paramref name="belongs"/> null: undoes that word: what it had replaced, put back as it was in the same step. Empty where it had replaced nothing; null is no undo.</param>
    public WorkCorrectionChange Correct(string project, string part, string piece, bool? belongs, string? seen, IReadOnlyList<WorkCorrection>? again = null) => Writing(db =>
    {
        var isTask = part.StartsWith(WorkPieces.TaskPart, StringComparison.Ordinal);
        var tooMany = $"This host keeps {_limits.Corrections} corrections of what belongs together; take one back first";
        var all = Rows<WorkCorrection>(db, "SELECT json FROM corrections WHERE project = $p AND part = $t", ("$p", project), ("$t", part));
        var here = all.FirstOrDefault(c => c.Piece == piece);
        if (again is not null)
        {
            var others = all.Where(c => c != here).ToList();
            // Where nothing was replaced the user had put the part nowhere, so where they put it now was said since.
            var moved = again.Count == 0 && !isTask && others.Any(c => c.Belongs);
            // Undone before, and its answer was lost.
            if (again.Count == 0 ? here is null && !moved : again.All(a => all.Any(c => c.Version == a.Version))) return new WorkCorrectionChange(null, []);
            if (seen != here?.Version || moved || others.Any(c => again.Any(a => a.Piece == c.Piece || (!isTask && a.Belongs && c.Belongs))))
                throw new Refusal(GoalRefusals.Changed, "What belongs to this work was changed meanwhile");
            if (here is not null) Remove(here);
            if (Count(db, "SELECT COUNT(*) FROM corrections") + again.Count > _limits.Corrections) throw Full(tooMany);
            foreach (var a in again) Add(a);
            return new WorkCorrectionChange(null, here is null ? [] : [here]);
        }
        if (here?.Belongs == belongs) return new WorkCorrectionChange(here, []);
        var last = isTask || belongs is null ? here : all.OrderByDescending(c => c.At).ThenByDescending(c => c.Version, StringComparer.Ordinal).FirstOrDefault();
        if (seen != last?.Version) throw new Refusal(GoalRefusals.Changed, "What belongs to this work was changed meanwhile");
        // A task can serve several pieces; anything else is in one, so where it was put before no longer holds, also when it is taken
        // out of a piece: it may have been put there under that piece's earlier name.
        var gone = all.Where(c => c == here || (belongs is not null && !isTask && c.Belongs)).ToList();
        gone.ForEach(Remove);
        if (belongs is not { } says) return new WorkCorrectionChange(null, gone);
        if (Count(db, "SELECT COUNT(*) FROM corrections") >= _limits.Corrections) throw Full(tooMany);
        var made = new WorkCorrection(project, part, piece, says, all.Aggregate(Now, (at, c) => Math.Max(at, c.At + 1)), GoalRules.NewVersion());
        Add(made);
        return new WorkCorrectionChange(made, gone);

        void Remove(WorkCorrection c) => Exec(db, "DELETE FROM corrections WHERE project = $p AND part = $t AND piece = $i", ("$p", project), ("$t", part), ("$i", c.Piece));
        void Add(WorkCorrection c) => Exec(db, "INSERT INTO corrections(project, part, piece, json) VALUES ($p, $t, $i, $j)",
            ("$p", project), ("$t", part), ("$i", c.Piece), ("$j", JsonSerializer.Serialize(c)));
    });

    // ---- suggestions ---------------------------------------------------------------------------------------------

    /// <param name="names">Everything the piece may have been recorded by (<see cref="GoalRules.NamesOf"/>).</param>
    /// <param name="goal">A goal's id, or null for <paramref name="title"/>.</param>
    /// <param name="under">The goal the piece is under now.</param>
    /// <param name="where">As for a link.</param>
    /// <param name="waits">Whether an open suggestion still waits for the user: it is shown, with work that is not merged.</param>
    /// <param name="gone">Whether the work of one that does not is known to be gone or merged. Work that could not be read is not.</param>
    public GoalSuggestion Suggest(string project, string piece, IReadOnlySet<string> names, string? goal, string? title, string? under, GoalSuggester from, string? where = null,
        Func<GoalSuggestion, bool>? waits = null, Func<GoalSuggestion, bool>? gone = null) => Writing(db =>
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
            if (named is not null ? s.GoalId != named.Id && !(s.GoalId is null && GoalRules.SameTitle(s.Title, named.Title)) : s.GoalId is not null || !GoalRules.SameTitle(s.Title, title!)) continue;
            if (k.Refused) throw new Refusal(GoalRefusals.RefusedBefore, "The user refused that for this piece of work; do not suggest it again");
            return s.GoalId is null ? s : s with { Title = named!.Title };
        }
        // Those the user is not shown are in nobody's way.
        var open = kept.Where(k => !k.Refused && waits?.Invoke(k.Suggestion) != false && (k.Suggestion.GoalId is not { } id || Find(db, id) is { Deleted: false })).ToList();
        if (open.Count >= _limits.Open) throw Full($"{_limits.Open} suggestions wait for the user already");
        if (open.Count(k => k.Suggestion.From.ProcessId == from.ProcessId) >= _limits.OpenOfTerminal)
            throw Full($"{_limits.OpenOfTerminal} suggestions from this terminal wait for the user already");
        if (kept.Count - _limits.Suggestions + 1 is > 0 and var over)
        {
            var leaving = kept.Where(k => k.Refused || gone?.Invoke(k.Suggestion) == true).OrderBy(k => k.Refused ? 0 : 1).ThenBy(k => k.RefusedAt ?? 0).ThenBy(k => k.Suggestion.At).ThenBy(k => k.Suggestion.Id, StringComparer.Ordinal).Take(over).ToList();
            if (leaving.Count < over) throw Full($"This host keeps {_limits.Suggestions} suggestions, and none can go: the user refused none, and each is newer than 30 days, or for work that is still there or could not be read. There is room again when the user takes or refuses one in the list of goals");
            foreach (var k in leaving) Exec(db, "DELETE FROM suggestions WHERE id = $id", ("$id", k.Suggestion.Id));
        }
        var made = new GoalSuggestion("suggestion_" + Guid.NewGuid().ToString("N"), project, piece, named?.Id, named?.Title ?? title!, from, Now);
        Put(db, new Kept(made, Now: where));
        return made;
    });

    /// <summary>Does what was suggested: makes the goal where there is none, and puts the piece under it.</summary>
    /// <param name="at">As for a link.</param>
    /// <param name="seen">As for a link.</param>
    public GoalChange Take(string id, GoalRules.Places? at = null, Seen? seen = null) => Writing(db =>
    {
        var kept = Suggested(db, id);
        var s = kept.Suggestion;
        List<Goal> made = [];
        Goal? goal;
        if (s.GoalId is { } known) goal = Living(db, known);
        else
        {
            // The user may have made it since, or taken the same title for another piece.
            goal = Rows<Goal>(db, "SELECT json FROM goals").Where(g => g is { Deleted: false, State: GoalStates.Open } && GoalRules.SameTitle(g.Title, s.Title))
                .OrderBy(g => g.CreatedAt).ThenBy(g => g.Id, StringComparer.Ordinal).FirstOrDefault();
            if (goal is null)
            {
                made.Add(Add(db, s.Title, null));
                goal = made[0];
            }
        }
        // Where its item went, if it did: the item may be gone from the backlog by now.
        var links = Choose(db, goal, s.Project, s.Piece, kept.Now, at ?? GoalRules.Places.None, seen);
        Exec(db, "DELETE FROM suggestions WHERE id = $id", ("$id", id));
        return new GoalChange(made, links);
    });

    public void Refuse(string id) => Writing(db =>
    {
        Put(db, Suggested(db, id) with { Refused = true, RefusedAt = Now });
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

    /// <summary>
    /// A project has another key now: its branches and items are under the same goals there, and what agents suggested, what the user corrected and
    /// the history go along. Of two choices for one piece the later holds, a goal taken off included. The links under the old key stay, for on
    /// another host the project may still have that key, and links are every host's: <see cref="LinkedProjects"/> leaves them out here. A copy is the
    /// same on every host that makes it.
    /// </summary>
    public void MoveProject(string from, string to)
    {
        if (_path is null) return;
        lock (_along)
        {
            _along[from] = to;
            _along.Remove(to); // it was the old one, and is in use again
        }
        if (!Reading(db => ToCopy(db).Count > 0 || Moving.Any(t => Rows<object>(db, $"SELECT json FROM {t} WHERE project = $p LIMIT 1", ("$p", from)).Count > 0))) return;
        Writing(db =>
        {
            foreach (var link in ToCopy(db))
            {
                var there = FindLink(db, to, link.Piece);
                if (there is null) RoomForLink(db);
                else KeepVersion(db, there);
                Put(db, link with { Project = to, Revision = (there?.Revision ?? 0) + 1, Past = GoalRules.PastAfter(there?.Version, there?.Past) });
            }
            Exec(db, "UPDATE link_versions SET project = $to, json = json_set(json, '$.project', $to) WHERE project = $from", ("$from", from), ("$to", to));
            Exec(db, "UPDATE suggestions SET project = $to, json = json_set(json, '$.Suggestion.project', $to) WHERE project = $from", ("$from", from), ("$to", to));
            Exec(db, "INSERT OR IGNORE INTO corrections(project, part, piece, json) SELECT $to, part, piece, json_set(json, '$.project', $to) FROM corrections WHERE project = $from",
                ("$from", from), ("$to", to));
            Exec(db, "DELETE FROM corrections WHERE project = $from", ("$from", from));
            return true;
        });

        List<GoalLink> ToCopy(SqliteConnection db) =>
            [.. Rows<GoalLink>(db, "SELECT json FROM links WHERE project = $p", ("$p", from))
                .Where(l => FindLink(db, to, l.Piece) is { } there ? l.ChangedAt > there.ChangedAt && l.Version != there.Version : l.GoalId is not null)];
    }

    private static readonly string[] Moving = ["link_versions", "suggestions", "corrections"];
    /// <summary>The projects that have another key on this host, and which (<see cref="MoveProject"/>).</summary>
    private readonly Dictionary<string, string> _along = new(StringComparer.Ordinal);

    /// <summary>Whether a link is one that is under its project's new key as well.</summary>
    private bool IsAlong(GoalLink link, IReadOnlySet<(string Project, string Piece)> records)
    {
        lock (_along) return _along.TryGetValue(link.Project, out var to) && records.Contains((to, link.Piece));
    }

    private static Refusal Full(string text) => new(GoalRefusals.Full, text);

    private Goal Add(SqliteConnection db, string title, string? dueOn)
    {
        RoomForGoalRecord(db);
        RoomForGoal(db);
        var now = Now;
        return Put(db, new Goal("goal_" + Guid.NewGuid().ToString("N"), title, GoalStates.Open, 1, now, now, dueOn) { Version = GoalRules.NewVersion() });
    }

    /// <summary>
    /// The user's choice for a piece. Several records can say something of one piece (its branch's, its item's, one from a host whose
    /// clock is fast), so the new one is made later than all of them, and it is no change only when what is shown says it already.
    /// <para>
    /// Those made while this host's clock was far ahead are no use to the others, which refuse them, and the new one would be none either.
    /// They are set back, in the order they had, as a new version: a host whose clock was as fast has them, and takes the new version over its copy.
    /// When they were made is not known, so they get the first times there are: with a later one they would win over what the user chose
    /// elsewhere since. One that also says something of other work, which this choice is not about, is only just later than what it held over there.
    /// Where the work was seen is not repaired on that other host: a sighting (<see cref="GoalLink.NowAt"/>) that is too far ahead there holds until
    /// its time has passed, or until the user chooses for that piece there.
    /// </para>
    /// </summary>
    /// <returns>The choice and what was set back for it; nothing where the piece was under no goal and is to be under none.</returns>
    private IReadOnlyList<GoalLink> Choose(SqliteConnection db, Goal? goal, string project, string piece, string? now, GoalRules.Places at, Seen? seen = null)
    {
        var all = Rows<GoalLink>(db, "SELECT json FROM links WHERE project = $p", ("$p", project));
        var mine = all.FirstOrDefault(l => l.Piece == piece);
        var place = at.Of(piece, now ?? mine?.Now);
        // What the work shows, and what the list of goals does: apart while an item that was on a branch is in line again.
        var shown = GoalRules.Last(all.Where(l => at.Of(l.Piece, l.Now) == place));
        var listed = GoalRules.Last(all.Where(l => (l.Now ?? l.Piece) == place));
        if (shown?.GoalId == goal?.Id && (listed is null || listed.GoalId == goal?.Id)) return (shown ?? listed) is { } same ? [same] : [];
        if (seen is { } s && s.Choice != shown?.Version && (listed is null || s.Choice != listed.Version))
            throw new Refusal(GoalRefusals.Changed, "The goal of this work was changed meanwhile", link: shown ?? listed);
        if (mine is null) RoomForLink(db);
        var moment = Now;
        // Everything that is shown where the new one will be, with its work or in the list, and whatever one that is set back is shown beside.
        string Shown(GoalLink l) => at.Of(l.Piece, l.Now);
        string Listed(GoalLink l) => l.Now ?? l.Piece;
        string[] Names(GoalLink l) => [l.Piece, Listed(l), Shown(l)];
        var listedAs = now ?? mine?.Now ?? piece;
        HashSet<string> names = new([piece, place, listedAs], StringComparer.Ordinal);
        List<GoalLink> touched;
        do touched = all.Where(l => Names(l).Any(names.Contains)).ToList();
        while (touched.Where(l => GoalRules.IsAhead(l, moment)).SelectMany(Names).Count(names.Add) > 0);
        var timed = touched.Where(l => !GoalRules.IsAhead(l.ChangedAt, moment)).ToList();
        List<GoalLink> back = [];
        long next = 0;
        foreach (var l in touched.Where(l => l != mine && GoalRules.IsAhead(l, moment)).OrderBy(l => l.ChangedAt).ThenBy(l => l.Revision))
        {
            var seenThen = l.NowAt is { } nowAt && GoalRules.IsAhead(nowAt, moment) ? l with { NowAt = moment } : l;
            if (!GoalRules.IsAhead(l.ChangedAt, moment))
            {
                back.Add(seenThen);
                continue;
            }
            // Where the new one does not take its place, it goes on holding over what it held over.
            next = timed.Where(t => t != mine && ((Shown(t) == Shown(l) && Shown(l) != place) || (Listed(t) == Listed(l) && Listed(l) != listedAs)))
                .Aggregate(next, (after, t) => Math.Max(after, t.ChangedAt + 1));
            back.Add(seenThen with { Revision = l.Revision + 1, ChangedAt = next++, Version = GoalRules.NewVersion(), Past = GoalRules.PastAfter(l.Version, l.Past) });
        }
        var when = timed.Concat(back).Aggregate(moment, (latest, l) => Math.Max(latest, l.ChangedAt + 1));
        var link = (mine ?? new GoalLink(project, piece, null, 0, 0)) with
        {
            GoalId = goal?.Id, Revision = (mine?.Revision ?? 0) + 1, ChangedAt = when, Version = GoalRules.NewVersion(), Past = GoalRules.PastAfter(mine?.Version, mine?.Past),
        };
        if ((now is not null && now != link.Now) || (link.NowAt is { } sighted && GoalRules.IsAhead(sighted, moment))) link = link with { Now = now ?? link.Now, NowAt = moment };
        // As on another host, which would have to refuse it.
        if (!GoalRules.IsProject(project) || !GoalRules.IsPiece(piece) || (link.Now is not null && !GoalRules.IsPiece(link.Now)))
            throw new Refusal(GoalRefusals.BadRequest, "This work cannot be kept under a goal: its name or its project's is too long, or no line of text");
        if (!GoalRules.IsSound(link)) throw new Refusal(GoalRefusals.BadRequest, "This choice cannot be kept: its record counts more changes than BeagleTerm does, or holds what other hosts refuse");
        foreach (var l in back) Put(db, l);
        Put(db, link);
        if (goal is not null)
            foreach (var done in Rows<Kept>(db, "SELECT json FROM suggestions WHERE project = $p AND refused = 0", ("$p", project))
                         .Where(k => at.Of(k.Suggestion.Piece, k.Now) == place && GoalRules.Means(k.Suggestion, goal)))
                Exec(db, "DELETE FROM suggestions WHERE id = $id", ("$id", done.Suggestion.Id));
        return [link, .. back];
    }

    private Goal Next(Goal to, Goal from) => to with
    {
        // A time that other hosts refuse is not carried on: the revision decides first, so the change holds over the old copy anyway.
        Revision = from.Revision + 1, ChangedAt = GoalRules.IsAhead(from, Now) ? Now : Math.Max(Now, from.ChangedAt), Version = GoalRules.NewVersion(), Past = GoalRules.PastAfter(from.Version, from.Past),
    };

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
        if (Count(db, "SELECT COUNT(*) FROM goals") >= _limits.GoalRecords) throw Full($"There is no room for a new goal: this host keeps {_limits.GoalRecords}, deleted ones among them. Restore one you deleted and give it the new title");
    }

    private void RoomForLink(SqliteConnection db)
    {
        if (Count(db, "SELECT COUNT(*) FROM links") >= _limits.Links) throw Full($"There is no room for another piece of work: this host keeps {_limits.Links} that have or had a goal. Those can still be put under any goal");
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

    private static void KeepVersion(SqliteConnection db, GoalLink lost)
    {
        Exec(db, "INSERT INTO link_versions(project, piece, json) VALUES ($p, $i, $j)", ("$p", lost.Project), ("$i", lost.Piece), ("$j", JsonSerializer.Serialize(lost)));
        Exec(db, "DELETE FROM link_versions WHERE project = $p AND piece = $i AND seq NOT IN " +
            "(SELECT seq FROM link_versions WHERE project = $p AND piece = $i ORDER BY seq DESC LIMIT $n)", ("$p", lost.Project), ("$i", lost.Piece), ("$n", MaxVersions));
    }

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
            return InOne(db, "BEGIN", () => read(db));
        }
        catch (Refusal refused) when (refused.Reason == GoalRefusals.NotSaved) { throw new Refusal(GoalRefusals.NotRead, refused.Message); }
        catch (Exception ex) when (ex is not Refusal and not OperationCanceledException) { throw Say(ex, "read"); }
    }

    private T Writing<T>(Func<SqliteConnection, T> change, int busyMs = 5000)
    {
        try
        {
            using var db = Open(busyMs);
            return InOne(db, "BEGIN IMMEDIATE", () => change(db));
        }
        catch (Exception ex) when (ex is not Refusal and not OperationCanceledException) { throw Say(ex, "saved"); }
    }

    /// <summary>One transaction, which looks first whether a newer build has taken the file over (a live upgrade): inside it none can any more.</summary>
    private T InOne<T>(SqliteConnection db, string begin, Func<T> work)
    {
        BeforeBegin?.Invoke();
        Exec(db, begin);
        try
        {
            NotNewer(db);
            var result = work();
            Exec(db, "COMMIT");
            return result;
        }
        catch
        {
            try { Exec(db, "ROLLBACK"); } catch (SqliteException) { /* already rolled back */ }
            throw;
        }
    }

    private static Refusal Say(Exception ex, string what)
    {
        if (ex is Refusal already) return already;
        ServerLog.Log($"goals: not {what} ({ex.GetType().Name}: {ex.Message})");
        return what == "read" ? new Refusal(GoalRefusals.NotRead, "This host cannot read its goals now")
            : new Refusal(GoalRefusals.NotSaved, "This host could not save it; nothing was changed");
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
                NotNewer(first); // Before its journal is touched, too.
                Exec(first, "PRAGMA journal_mode = WAL");
                InOne(first, "BEGIN IMMEDIATE", () =>
                {
                    Exec(first, "CREATE TABLE IF NOT EXISTS goals(id TEXT PRIMARY KEY, deleted INTEGER NOT NULL, json TEXT NOT NULL)");
                    Exec(first, "CREATE TABLE IF NOT EXISTS links(project TEXT NOT NULL, piece TEXT NOT NULL, json TEXT NOT NULL, PRIMARY KEY(project, piece))");
                    Exec(first, "CREATE TABLE IF NOT EXISTS suggestions(id TEXT PRIMARY KEY, project TEXT NOT NULL, piece TEXT NOT NULL, refused INTEGER NOT NULL, at INTEGER NOT NULL, json TEXT NOT NULL)");
                    Exec(first, "CREATE TABLE IF NOT EXISTS versions(seq INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL, json TEXT NOT NULL)");
                    Exec(first, "CREATE INDEX IF NOT EXISTS versions_of ON versions(id, seq)");
                    Exec(first, "CREATE TABLE IF NOT EXISTS link_versions(seq INTEGER PRIMARY KEY AUTOINCREMENT, project TEXT NOT NULL, piece TEXT NOT NULL, json TEXT NOT NULL)");
                    Exec(first, "CREATE INDEX IF NOT EXISTS link_versions_of ON link_versions(project, piece, seq)");
                    Exec(first, "CREATE TABLE IF NOT EXISTS corrections(project TEXT NOT NULL, part TEXT NOT NULL, piece TEXT NOT NULL, json TEXT NOT NULL, PRIMARY KEY(project, part, piece))");
                    Exec(first, $"PRAGMA user_version = {SchemaVersion}");
                    return true;
                });
                _prepared = true;
            }
        }
        // From here on a file that is missing is a fault to be said, never an empty list of goals.
        return Connect(SqliteOpenMode.ReadWrite, busyMs);
    }

    private static void NotNewer(SqliteConnection db)
    {
        if (Count(db, "PRAGMA user_version") > SchemaVersion)
            throw new Refusal(GoalRefusals.Newer, "This host's goals were written by a newer BeagleTerm; update this one to see and change them");
    }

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
