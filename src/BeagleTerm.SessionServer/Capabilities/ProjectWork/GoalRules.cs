using System.Globalization;
using System.Security.Cryptography;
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
    internal const long MaxAheadMs = 30L * 24 * 60 * 60 * 1000;
    /// <summary>What a record may carry that this build does not know, names and values together, and how deep it may go.</summary>
    internal const int MaxUnknownChars = 4000;
    internal const int MaxUnknownDepth = 8;
    /// <summary>How many earlier versions a record names. An older copy further back is taken for one that says something else, and is kept once more than needed.</summary>
    internal const int MaxPast = 20;
    private const int VersionChars = 8;

    internal const string Item = "item:";
    internal const string Branch = "branch:";
    internal const string Terminal = "terminal:";

    /// <summary>
    /// The copy that holds, the same on every host whatever order the copies meet in. What the content decides at the end is
    /// arbitrary, and only has to be the same everywhere.
    /// </summary>
    public static Goal Newer(Goal mine, Goal theirs) =>
        Compare((mine.Revision, mine.ChangedAt), (theirs.Revision, theirs.ChangedAt), () => string.CompareOrdinal(Content(mine), Content(theirs))) >= 0 ? mine : theirs;

    /// <summary>As for a goal. Where the item went is no part of the choice: the last sighting holds, whichever copy wins.</summary>
    public static GoalLink Newer(GoalLink mine, GoalLink theirs)
    {
        var winner = Compare((mine.Revision, mine.ChangedAt), (theirs.Revision, theirs.ChangedAt), 
            () => string.CompareOrdinal(Content(mine with { Now = null, NowAt = null }), Content(theirs with { Now = null, NowAt = null }))) >= 0 ? mine : theirs;
        var seen = Compare((mine.NowAt ?? -1, 0), (theirs.NowAt ?? -1, 0), () => string.CompareOrdinal(mine.Now, theirs.Now)) >= 0 ? mine : theirs;
        return winner with { Now = seen.Now, NowAt = seen.NowAt };
    }

    /// <summary>A record as text, its fields by name: a build that knows a field and one that only passes it on must come to the same order.</summary>
    private static string Content<T>(T record) =>
        string.Join('\n', JsonSerializer.SerializeToElement(record).EnumerateObject().OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => $"{f.Name}:{f.Value.GetRawText()}"));

    public static string NewVersion() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(VersionChars / 2));

    /// <summary>The <c>past</c> of what is made from a version.</summary>
    public static string? PastAfter(string? version, string? past) => version is null ? past : string.Join(' ', Names(past).Prepend(version).Take(MaxPast));

    /// <summary>Whether a copy that is replaced says something the one that holds was not made from: it goes to the history. One that is only older does not.</summary>
    public static bool IsLost(string? mine, string? holds, string? past) => mine is null || (mine != holds && !Names(past).Contains(mine));

    private static string[] Names(string? past) => past?.Split(' ') ?? [];

    private static bool IsVersion(string? version) => version is { Length: VersionChars } && version.All(char.IsAsciiHexDigitLower);

    private static bool IsNamed(string? version, string? past) => IsVersion(version)
        && (past is null || (past.Length <= MaxPast * (VersionChars + 1) && Names(past).All(IsVersion)));

    private static bool IsSound(UnknownFields? more) => more is null
        || (more.Sum(f => (long)f.Key.Length + f.Value.GetRawText().Length) <= MaxUnknownChars && more.Values.All(v => IsWithin(v, MaxUnknownDepth)));

    private static bool IsWithin(JsonElement value, int depth) => value.ValueKind switch
    {
        JsonValueKind.Object => depth > 0 && value.EnumerateObject().All(f => IsWithin(f.Value, depth - 1)),
        JsonValueKind.Array => depth > 0 && value.EnumerateArray().All(v => IsWithin(v, depth - 1)),
        _ => true,
    };

    private static int Compare((long, long) a, (long, long) b, Func<int> content) => a.CompareTo(b) is not 0 and var by ? by : content();

    /// <summary>The title as it is kept, or null for one that is empty, too long, or no line of text.</summary>
    public static string? Title(string? title) =>
        title?.Trim() is { Length: > 0 and <= MaxTitleChars } t && !t.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029') ? t : null;

    public static bool IsDay(string day) => Day(day) is { Year: >= 1970 and < 3000 };

    public static DateOnly? Day(string? day) =>
        DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    public static bool IsProject(string? project) => project is { Length: > 0 and <= MaxProjectChars } && !project.Any(char.IsControl);

    public static bool IsPiece(string? piece) => piece is { Length: <= MaxPieceChars } && !piece.Any(char.IsControl)
        && (Named(piece, Item) || Named(piece, Branch) || Named(piece, Terminal)
            || (Named(piece, "pr:") && int.TryParse(piece.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var pr) && pr > 0));

    /// <summary>What can belong to a piece: work that is a piece where nothing joins it, a branch apart, or a tracker's task.</summary>
    public static bool IsPart(string? part) => part is not null && (part.StartsWith(WorkPieces.TaskPart, StringComparison.Ordinal)
        ? part.Length > WorkPieces.TaskPart.Length && part.Length <= WorkPieces.TaskPart.Length + MaxIdChars && !part.Any(char.IsControl)
        : IsPiece(part) && !Named(part, Branch));

    private static bool Named(string piece, string kind) => piece.Length > kind.Length && piece.StartsWith(kind, StringComparison.Ordinal);

    /// <summary>Whether a copy another host sent can be kept.</summary>
    public static bool IsSound(Goal g) => g.Id is { Length: > 0 and <= MaxIdChars } && !g.Id.Any(char.IsControl) && g.Title is not null && Title(g.Title) == g.Title
        && g.State is GoalStates.Open or GoalStates.Done && IsVersion(g.Revision, g.ChangedAt) && g.CreatedAt is >= 0 and <= MaxTime
        && (g.DueOn is null || IsDay(g.DueOn)) && IsNamed(g.Version, g.Past) && IsSound(g.More);

    public static bool IsSound(GoalLink l) => IsProject(l.Project) && IsPiece(l.Piece) && IsVersion(l.Revision, l.ChangedAt)
        && (l.GoalId is null || (l.GoalId is { Length: > 0 and <= MaxIdChars } id && !id.Any(char.IsControl)))
        && (l.Now is null == l.NowAt is null) && (l.Now is null || (IsPiece(l.Now) && l.NowAt is >= 0 and <= MaxTime))
        && IsNamed(l.Version, l.Past) && IsSound(l.More);

    /// <summary>Whether a correction the window sends back can have been this host's.</summary>
    public static bool IsSound(WorkCorrection c, long now) => IsProject(c.Project) && IsPart(c.Part) && IsPiece(c.Piece) && IsVersion(c.Version) && c.At >= 0 && !IsAhead(c.At, now);

    /// <summary>
    /// Whether a record's time is further ahead of this host's clock than clocks that are merely off. The user's next choice for a piece
    /// is made later than all there are, so one at the end of time would let none follow.
    /// </summary>
    public static bool IsAhead(Goal g, long now) => IsAhead(g.ChangedAt, now);

    public static bool IsAhead(GoalLink l, long now) => IsAhead(l.ChangedAt, now) || (l.NowAt is { } at && IsAhead(at, now));

    public static bool IsAhead(long at, long now) => at > now + MaxAheadMs;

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
        var places = new Places(pieces);
        var links = held.Links.Where(l => l.Project == project).ToLookup(l => places.Of(l.Piece, l.Now), StringComparer.Ordinal);
        var suggestions = held.Suggestions.Where(s => s.Suggestion.Project == project).ToLookup(s => places.Of(s.Suggestion.Piece, s.Now), StringComparer.Ordinal);
        return pieces.Select(p =>
        {
            var chosen = Last(links[p.Id]);
            var goal = chosen?.GoalId is { } id && held.Goals.GetValueOrDefault(id) is { Deleted: false } g ? g : null;
            return p with
            {
                Goal = goal is null ? null : new WorkGoal(goal.Id, goal.Title, goal.State, goal.DueOn),
                GoalChoice = chosen?.Version,
                Suggestions = [.. suggestions[p.Id].Select(s => s.Suggestion).Where(s => goal is null || !Means(s, goal))],
            };
        }).ToList();
    }

    /// <summary>Whether a suggestion is for this goal, by its id or as a goal to be made under the same title.</summary>
    public static bool Means(GoalSuggestion suggestion, Goal goal) => suggestion.GoalId is { } id ? id == goal.Id : SameTitle(suggestion.Title, goal.Title);

    public static bool SameTitle(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Of the records that say something of one piece, the last choice.</summary>
    internal static GoalLink? Last(IEnumerable<GoalLink> links) =>
        links.OrderByDescending(l => l.ChangedAt).ThenByDescending(l => l.Revision).ThenBy(l => l.Piece, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>By goal, the pieces under it, each where it was last seen, whether or not there is still work on it.</summary>
    public static ILookup<string, GoalPiece> PiecesByGoal(GoalStore.Held held) => held.Links.GroupBy(l => (l.Project, Piece: l.Now ?? l.Piece))
        .Select(g => (g.Key, Last: Last(g)!)).Select(g => (Piece: new GoalPiece(g.Key.Project, g.Key.Piece, g.Last.Version), g.Last.GoalId)).Where(p => p.GoalId is not null).ToLookup(p => p.GoalId!, p => p.Piece, StringComparer.Ordinal);

    /// <summary>
    /// The records of backlog items that are proven to work on a branch other than the one that is known. Where the user put one is
    /// no proof: it may be taken back, and what is recorded here goes to other hosts.
    /// </summary>
    public static IReadOnlyList<GoalStore.Move> Moves(IReadOnlyList<WorkPiece> pieces, string project, GoalStore.Held held)
    {
        var recorded = held.Links.Where(l => l.Project == project).Select(l => (l.Piece, l.Now))
            .Concat(held.Suggestions.Where(s => s.Suggestion.Project == project).Select(s => (s.Suggestion.Piece, s.Now)))
            .Where(r => Named(r.Piece, Item)).ToLookup(r => r.Piece, r => r.Now, StringComparer.Ordinal);
        return recorded.Count == 0 ? [] : [.. pieces.Where(p => Named(p.Id, Branch)).SelectMany(p => p.Backlog.Where(i => i.By != WorkLinkProofs.User).Select(i => Item + i.Id)
            .Where(i => recorded[i].Any(now => now != p.Id)).Select(i => new GoalStore.Move(project, i, p.Id)))];
    }

    /// <summary>
    /// Which piece a record is about: the one that has the item, or that is still what was named; where it was seen to go only when
    /// there is neither.
    /// </summary>
    internal sealed class Places
    {
        /// <summary>No work is there now.</summary>
        public static readonly Places None = new([]);

        private readonly Dictionary<string, string> _byItem = new(StringComparer.Ordinal);
        private readonly HashSet<string> _ids;

        public Places(IReadOnlyList<WorkPiece> pieces)
        {
            _ids = pieces.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var piece in pieces)
                foreach (var item in piece.Backlog) _byItem.TryAdd(Item + item.Id, piece.Id);
        }

        public string Of(string recordedBy, string? now) => _byItem.GetValueOrDefault(recordedBy) ?? (_ids.Contains(recordedBy) ? recordedBy : now ?? recordedBy);
    }
}
