using System.Globalization;
using System.Text.Json;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>What holds for goals whichever host keeps them: which of two copies wins, what is a goal at all, and which goal a piece is under. Pure.</summary>
internal static class GoalRules
{
    internal const int MaxTitleChars = 200;
    internal const int MaxIdChars = 100;
    internal const int MaxProjectChars = 1000;
    internal const int MaxPieceChars = 300;
    /// <summary>Far above any number of edits, and far below where one more would overflow.</summary>
    internal const long MaxRevision = 1_000_000_000_000;
    internal const long MaxTime = 253_402_300_799_999;

    private const string Item = "item:";
    internal const string Branch = "branch:";
    internal const string Terminal = "terminal:";

    /// <summary>
    /// The copy that holds, the same on every host whatever order the copies meet in. What the content decides at the end is
    /// arbitrary, and only has to be the same everywhere.
    /// </summary>
    public static Goal Newer(Goal mine, Goal theirs) =>
        Compare((mine.Revision, mine.ChangedAt), (theirs.Revision, theirs.ChangedAt), () => string.CompareOrdinal(JsonSerializer.Serialize(mine), JsonSerializer.Serialize(theirs))) >= 0 ? mine : theirs;

    /// <summary>As for a goal. Where the item went is no part of the choice: the last sighting holds, whichever copy wins.</summary>
    public static GoalLink Newer(GoalLink mine, GoalLink theirs)
    {
        var winner = Compare((mine.Revision, mine.ChangedAt), (theirs.Revision, theirs.ChangedAt), () => string.CompareOrdinal(mine.GoalId, theirs.GoalId)) >= 0 ? mine : theirs;
        var seen = Compare((mine.NowAt ?? -1, 0), (theirs.NowAt ?? -1, 0), () => string.CompareOrdinal(mine.Now, theirs.Now)) >= 0 ? mine : theirs;
        return winner with { Now = seen.Now, NowAt = seen.NowAt };
    }

    private static int Compare((long, long) a, (long, long) b, Func<int> content) => a.CompareTo(b) is not 0 and var by ? by : content();

    /// <summary>The title as it is kept, or null for one that is empty, too long, or no line of text.</summary>
    public static string? Title(string? title) =>
        title?.Trim() is { Length: > 0 and <= MaxTitleChars } t && !t.Any(char.IsControl) ? t : null;

    public static bool IsDay(string day) => Day(day) is { Year: >= 1970 and < 3000 };

    public static DateOnly? Day(string? day) =>
        DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    public static bool IsProject(string? project) => project is { Length: > 0 and <= MaxProjectChars } && !project.Any(char.IsControl);

    public static bool IsPiece(string? piece) => piece is { Length: <= MaxPieceChars } && !piece.Any(char.IsControl)
        && (Named(piece, Item) || Named(piece, Branch) || Named(piece, Terminal)
            || (Named(piece, "pr:") && int.TryParse(piece.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var pr) && pr > 0));

    private static bool Named(string piece, string kind) => piece.Length > kind.Length && piece.StartsWith(kind, StringComparison.Ordinal);

    /// <summary>Whether a copy another host sent can be kept.</summary>
    public static bool IsSound(Goal g) => g.Id is { Length: > 0 and <= MaxIdChars } && !g.Id.Any(char.IsControl) && g.Title is not null && Title(g.Title) == g.Title
        && g.State is GoalStates.Open or GoalStates.Done && IsVersion(g.Revision, g.ChangedAt) && g.CreatedAt is >= 0 and <= MaxTime
        && (g.DueOn is null || IsDay(g.DueOn));

    public static bool IsSound(GoalLink l) => IsProject(l.Project) && IsPiece(l.Piece) && IsVersion(l.Revision, l.ChangedAt)
        && (l.GoalId is null || (l.GoalId is { Length: > 0 and <= MaxIdChars } id && !id.Any(char.IsControl)))
        && (l.Now is null == l.NowAt is null) && (l.Now is null || (IsPiece(l.Now) && l.NowAt is >= 0 and <= MaxTime));

    private static bool IsVersion(long revision, long at) => revision is > 0 and <= MaxRevision && at is >= 0 and <= MaxTime;

    /// <summary>
    /// What a piece is recorded by. A terminal's piece goes with the terminal, so one the backlog started is recorded by its item,
    /// which the work keeps when it gets a branch.
    /// </summary>
    public static string RecordedBy(string piece, IEnumerable<Backlog.BacklogItem> items) => Named(piece, Terminal)
        && items.FirstOrDefault(i => i.IsActive && i.ProcessId == piece[Terminal.Length..]) is { } item ? Item + item.Id : piece;

    /// <summary>Everything a piece may have been recorded by: its own id, and the backlog items that are proven to be part of it.</summary>
    public static IReadOnlySet<string> NamesOf(WorkPiece piece) => piece.Backlog.Select(i => Item + i.Id).Append(piece.Id).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The pieces of a project with their goals and the open suggestions for them. Of several records that say something of one piece
    /// (its branch's, its item's) the last choice holds, and that may be to have none.
    /// </summary>
    public static IReadOnlyList<WorkPiece> With(IReadOnlyList<WorkPiece> pieces, string project, GoalStore.Held held)
    {
        var links = Placed(pieces, held.Links.Where(l => l.Project == project), l => l.Piece, l => l.Now);
        var suggestions = Placed(pieces, held.Suggestions.Where(s => s.Suggestion.Project == project), s => s.Suggestion.Piece, s => s.Now);
        return pieces.Select(p =>
        {
            var chosen = Last(links[p.Id]);
            var goal = chosen?.GoalId is { } id && held.Goals.GetValueOrDefault(id) is { Deleted: false } g ? g : null;
            return p with
            {
                Goal = goal is null ? null : new WorkGoal(goal.Id, goal.Title, goal.State, goal.DueOn),
                Suggestions = [.. suggestions[p.Id].Where(s => s.Suggestion.GoalId is null || s.Suggestion.GoalId != goal?.Id).Select(s => s.Suggestion)],
            };
        }).ToList();
    }

    /// <summary>Of the records that say something of one piece, the last choice.</summary>
    internal static GoalLink? Last(IEnumerable<GoalLink> links) =>
        links.OrderByDescending(l => l.ChangedAt).ThenByDescending(l => l.Revision).ThenBy(l => l.Piece, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>By goal, the pieces under it, each where it was last seen, whether or not there is still work on it.</summary>
    public static ILookup<string, GoalPiece> PiecesByGoal(GoalStore.Held held) => held.Links.GroupBy(l => new GoalPiece(l.Project, l.Now ?? l.Piece))
        .Select(g => (Piece: g.Key, Last(g)!.GoalId)).Where(p => p.GoalId is not null).ToLookup(p => p.GoalId!, p => p.Piece, StringComparer.Ordinal);

    /// <summary>The records of backlog items that are proven to work on a branch other than the one that is known.</summary>
    public static IReadOnlyList<GoalStore.Move> Moves(IReadOnlyList<WorkPiece> pieces, string project, GoalStore.Held held)
    {
        var recorded = held.Links.Where(l => l.Project == project).Select(l => (l.Piece, l.Now))
            .Concat(held.Suggestions.Where(s => s.Suggestion.Project == project).Select(s => (s.Suggestion.Piece, s.Now)))
            .Where(r => Named(r.Piece, Item)).ToLookup(r => r.Piece, r => r.Now, StringComparer.Ordinal);
        return recorded.Count == 0 ? [] : [.. pieces.Where(p => Named(p.Id, Branch)).SelectMany(p => p.Backlog.Select(i => Item + i.Id)
            .Where(i => recorded[i].Any(now => now != p.Id)).Select(i => new GoalStore.Move(project, i, p.Id)))];
    }

    /// <summary>
    /// By piece, the records about it: the piece that has the item, or that is still what was named; where it was seen to go only when
    /// there is neither.
    /// </summary>
    private static ILookup<string, T> Placed<T>(IReadOnlyList<WorkPiece> pieces, IEnumerable<T> records, Func<T, string> recordedBy, Func<T, string?> now)
    {
        var byItem = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var piece in pieces)
            foreach (var item in piece.Backlog) byItem.TryAdd(Item + item.Id, piece.Id);
        var ids = pieces.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        return records.ToLookup(r => byItem.GetValueOrDefault(recordedBy(r)) ?? (ids.Contains(recordedBy(r)) ? recordedBy(r) : now(r) ?? recordedBy(r)), StringComparer.Ordinal);
    }
}
