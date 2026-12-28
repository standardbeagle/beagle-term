namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// The commits a branch should become, oldest first. Each step names the commits it is made of: the first one gives
/// it its message, the others are folded into it. A commit in neither list is one the plan does not know about.
/// <see cref="Messages"/> holds the messages the user wrote. One counts while its commit comes first in a step, and
/// stays in the plan while that commit is folded or dropped, so taking the commit out again brings it back.
/// <see cref="Answers"/> stay too: one whose texts do not come up now may fit again after the next edit.
/// <see cref="Uncommitted"/> are changed files that go into one of the commits, last in its step. While that commit is
/// dropped they stay out, and so uncommitted.
/// <see cref="Chosen"/> are files of which only some changes do.
/// <see cref="Splits"/> are commits taken apart. Everywhere else in the plan such a commit is named by its pieces.
/// </summary>
public sealed record HistoryPlan(
    IReadOnlyList<IReadOnlyList<string>> Steps, IReadOnlyList<string> Dropped, IReadOnlyList<HistoryMessage>? Messages = null,
    IReadOnlyList<HistoryAnswer>? Answers = null, IReadOnlyList<HistoryUncommitted>? Uncommitted = null,
    IReadOnlyList<HistorySplit>? Splits = null, IReadOnlyList<HistoryChosen>? Chosen = null)
{
    /// <summary>Never null: a draft saved before messages could be edited has none.</summary>
    public IReadOnlyList<HistoryMessage> Messages { get; init; } = Messages ?? [];
    public IReadOnlyList<HistoryAnswer> Answers { get; init; } = Answers ?? [];
    public IReadOnlyList<HistoryUncommitted> Uncommitted { get; init; } = Uncommitted ?? [];
    public IReadOnlyList<HistorySplit> Splits { get; init; } = Splits ?? [];
    /// <summary>Not in <see cref="Uncommitted"/>: a session server that does not know chosen changes would put in the whole file.</summary>
    public IReadOnlyList<HistoryChosen> Chosen { get; init; } = Chosen ?? [];

    /// <summary>Every commit the plan names, itself or by a piece.</summary>
    public IEnumerable<string> Commits => Steps.SelectMany(s => s).Concat(Dropped).Select(HistorySplit.CommitOf).Distinct(StringComparer.Ordinal);

    public static HistoryPlan Unedited(IReadOnlyList<string> range) => new([.. range.Select(h => (IReadOnlyList<string>)[h])], []);

    /// <summary>
    /// The plan for the commits the branch has now (<paramref name="commits"/>, oldest first). The branch can move after
    /// the plan was made: a commit that left the range is taken out, and a commit the plan never saw is put in, after
    /// the commit it follows on the branch, or last when it is newer than all the plan knows. So no commit is ever
    /// left out that the user did not drop.
    /// </summary>
    public HistoryPlan For(IReadOnlyList<string> commits)
    {
        var onBranch = commits.ToHashSet(StringComparer.Ordinal);
        HistorySplit[] splits = [.. Splits.Where(s => s.Pieces.Count > 0 && onBranch.Contains(s.Hash)).DistinctBy(s => s.Hash)];
        var piecesOf = splits.ToDictionary(s => s.Hash, s => s.Names, StringComparer.Ordinal);
        string[] range = [.. commits.SelectMany(h => piecesOf.GetValueOrDefault(h) ?? [h])];
        var inRange = range.ToHashSet(StringComparer.Ordinal);
        var placed = new HashSet<string>(StringComparer.Ordinal);
        var steps = new List<IReadOnlyList<string>>();
        foreach (var step in Steps)
        {
            string[] kept = [.. step.Where(h => inRange.Contains(h) && placed.Add(h))];
            if (kept.Length > 0) steps.Add(kept);
        }
        string[] dropped = [.. Dropped.Where(h => inRange.Contains(h) && placed.Add(h))];

        var newestKnown = -1;
        for (var i = 0; i < range.Length; i++) if (placed.Contains(range[i])) newestKnown = i;
        for (var i = 0; i < range.Length; i++)
        {
            if (placed.Contains(range[i])) continue;
            var at = steps.Count;
            if (i < newestKnown)
            {
                at = 0;
                for (var before = i - 1; before >= 0 && at == 0; before--)
                    at = steps.FindIndex(s => s.Contains(range[before])) + 1;
            }
            steps.Insert(at, [range[i]]);
            placed.Add(range[i]);
        }
        // Splitting a commit, or putting it together again, must not lose the file that goes into it.
        string Now(string name) => inRange.Contains(name) ? name
            : HistorySplit.CommitOf(name) is var commit && piecesOf.TryGetValue(commit, out var pieces) ? pieces[^1] : commit;
        return new HistoryPlan(steps, dropped, [.. Messages.Where(m => inRange.Contains(m.Hash))], Answers,
            [.. Uncommitted.Select(u => u with { Into = Now(u.Into) }).Where(u => inRange.Contains(u.Into))], splits,
            [.. Chosen.Select(u => u with { Into = Now(u.Into) }).Where(u => inRange.Contains(u.Into))]);
    }

    public bool ChangesNothing(IReadOnlyList<string> range) =>
        Dropped.Count == 0 && !Splits.Any(s => range.Contains(s.Hash)) && !Messages.Any(m => range.Contains(m.Hash)) && !Uncommitted.Any(u => range.Contains(u.Into))
        && !Chosen.Any(u => range.Contains(u.Into))
        && Steps.Count == range.Count && Steps.Select((s, i) => s.Count == 1 && s[0] == range[i]).All(same => same);
}

/// <summary>The whole message, title and body, that the user gave to the commit <see cref="Hash"/>.</summary>
public sealed record HistoryMessage(string Hash, string Text);

/// <summary>The changed file <see cref="Path"/>, from the top of the worktree, goes into the commit <see cref="Into"/>.</summary>
public sealed record HistoryUncommitted(string Path, string Into);

/// <summary>
/// Only these changes of the file <see cref="Path"/> go into the commit <see cref="Into"/>: <see cref="Parts"/> are their places in the
/// diff that <see cref="Diff"/> names (<see cref="HistoryCommitChanges.Diff"/>). Once the file is saved again they could mean other
/// lines, so then they count for nothing.
/// </summary>
public sealed record HistoryChosen(string Path, string Into, IReadOnlyList<int> Parts, string Diff);

/// <summary>
/// The commit <see cref="Hash"/> in pieces, first to last. <see cref="Pieces"/> says what goes into each but the last: that one
/// has all the rest, so nothing of the commit can be left out by mistake.
/// </summary>
public sealed record HistorySplit(string Hash, IReadOnlyList<IReadOnlyList<HistoryChoice>> Pieces)
{
    /// <summary>What the plan calls the pieces.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> Names { get; } = [.. Enumerable.Range(1, Pieces.Count + 1).Select(n => $"{Hash}/{n}")];

    /// <summary>The commit a name in a plan stands for: itself, or the one it is a piece of.</summary>
    public static string CommitOf(string name) => name.IndexOf('/') is >= 0 and var end ? name[..end] : name;

    /// <summary>Which piece of its commit a name stands for, from 1; 0 for a whole commit.</summary>
    public static int PieceOf(string name) =>
        name.IndexOf('/') is >= 0 and var end && int.TryParse(name.AsSpan(end + 1), out var piece) ? piece : 0;
}

/// <summary>
/// Changes of one file in a commit, by their place in the commit's own diff (<see cref="HistoryChanges"/>), which never
/// changes. Without <see cref="Parts"/> the whole file.
/// </summary>
public sealed record HistoryChoice(string Path, IReadOnlyList<int>? Parts = null);

/// <summary>One state of the draft the user can go back to.</summary>
public sealed record HistoryVersion(string Name, HistoryPlan Plan);

/// <summary>
/// The user's edits to one branch, which have changed nothing in the repository yet. <see cref="At"/> says which
/// version is on screen: 0 is the branch as it is, n is the n-th of <see cref="Versions"/>.
/// </summary>
public sealed record HistoryDraft(long Version, int At, IReadOnlyList<HistoryVersion> Versions)
{
    public static readonly HistoryDraft None = new(0, 0, []);
    public HistoryPlan? Plan => At == 0 ? null : Versions[At - 1].Plan;
    public HistoryDraftState State => new(Version, At, [.. Versions.Select(v => v.Name)]);
}

/// <summary>
/// What a view needs to know of a draft. <see cref="Version"/> goes back with every edit, so an edit made on an older
/// state is refused instead of replacing someone's work. 0 means there never was a draft.
/// </summary>
public sealed record HistoryDraftState(long Version, int At, IReadOnlyList<string> Versions)
{
    /// <summary>Commits the draft names that this branch no longer has, for example after an amend.</summary>
    public int Gone { get; init; }
}
