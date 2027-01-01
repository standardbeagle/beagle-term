using System.Collections.Concurrent;
using System.Diagnostics;
using BeagleTerm.Capabilities;
using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.HostDuties;
using BeagleTerm.SessionServer.Lifetimes;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>The branches of one project on this host, as they were at <paramref name="At"/>.</summary>
/// <param name="Problem">Why some of them, or all, could not be read. Nobody may take what is missing for merged.</param>
/// <param name="Dropped">Branches that were given up on record and are still there: their folder was in use, or the remote out of reach.</param>
/// <param name="Unread">A repository of it could not be read at all, so there can be branches that are not in the list.</param>
internal sealed record ProjectBranches(string Project, DateTime At, IReadOnlyList<BranchWork> Branches, string? Problem, IReadOnlyList<string> Dropped, bool Unread = false)
{
    public IEnumerable<BranchWork> Leftovers => Branches.Where(b => b.Standing == BranchStanding.Leftover);
    /// <summary>Those with work that is not finished: neither on main, or the branch it ends on, nor merged by a pull request.</summary>
    public IEnumerable<BranchWork> NotOnMain => Branches.Where(b => b.Standing != BranchStanding.Merged);
}

/// <summary>Who is in a branch's folder now, and who was seen on the branch last.</summary>
/// <param name="AtWork">The terminals whose agent works there at this moment.</param>
/// <param name="InUse">Somebody has the folder open, at work or not: it is not taken from under them.</param>
/// <param name="LastAt">When somebody was last at it, those who only came to settle it left out.</param>
internal sealed record BranchWorkers(IReadOnlyList<string> AtWork, bool InUse, string? Agent, DateTime? LastAt = null)
{
    public static readonly BranchWorkers None = new([], false, null);
    /// <summary>Until when an agent may have changed files in its folder; null: <see cref="LastAt"/> says all there is.</summary>
    public DateTime? WorkedUntil { get; init; }
}

/// <summary>
/// The one owner of the question "which work of this project is not finished?": on main, or merged by a pull request into the branch it was for (statewalk model <c>branch-lifecycle</c>). It reads every
/// branch and worktree of the project's repositories on this host (<see cref="BranchReader"/>), what GitHub was last heard to say of their
/// requests, and who is at work, and judges each by <see cref="BranchRule"/>. Every client and the backlog ask here.
/// <para>
/// It also holds the only two ways a branch goes: <see cref="TidyAsync"/> once its work is on main, and <see cref="DropAsync"/>, which is
/// on record with a copy of its commits.
/// </para>
/// </summary>
internal sealed partial class BranchLedger(BacklogMain main, BranchDrops drops, TimeProvider? time = null)
{
    internal const int MaxReason = 500;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly BranchReader _reader = new(main, time);
    private readonly ConcurrentDictionary<string, ProjectBranches> _last = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    /// <summary>The worktrees an agent was at work in at the last look.</summary>
    private readonly ConcurrentDictionary<string, bool> _atWork = new(StringComparer.Ordinal);

    /// <summary>Folders of the project's repositories on this host.</summary>
    public Func<string, IReadOnlyList<string>> FoldersOf { get; init; } = _ => [];
    /// <summary>The branches other than main that the project's work ends on.</summary>
    public Func<string, BaseBranches> BasesOf { get; init; } = _ => BaseBranches.None;
    /// <summary>What GitHub says of the project; null: it could not be asked.</summary>
    public Func<string, CancellationToken, Task<GitHubWork?>> RequestsOf { get; init; } = (_, _) => Task.FromResult<GitHubWork?>(null);
    public Func<string, BranchFacts, BranchWorkers> WorkersOf { get; init; } = (_, _) => BranchWorkers.None;
    /// <summary>How long nobody has touched a branch before its work counts as left behind.</summary>
    public TimeSpan Quiet { get; set; } = BranchRule.DefaultQuiet;
    public BranchDrops Drops => drops;
    /// <summary>What still needs a worktree or a branch; null: nobody put that down, as in a test without a server.</summary>
    public LifetimeKeeper? Lifetimes { get; init; }

    /// <summary>The switch, the limit and the findings of the clean-up after a merge.</summary>
    public MergedCleanup Merged { get; init; } = new();
    /// <summary>Held by whoever removes what is merged, or brings it back.</summary>
    private readonly SemaphoreSlim _removing = new(1, 1);

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>The last look; null: there was none in this daemon's life.</summary>
    public ProjectBranches? Last(string project) => _last.GetValueOrDefault(project);

    /// <summary>The branches as they are. Who only follows them (<paramref name="now"/> false) takes the files of a worktree as they were last read, unless something says that they changed.</summary>
    /// <param name="decides">The branches whose files are read now all the same, since something is done about them.</param>
    public async Task<ProjectBranches> LookAsync(string project, CancellationToken ct, bool now = true, Func<BranchFacts, bool>? decides = null)
    {
        var gate = _gates.GetOrAdd(project, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (git, began) = (RepositoryGit.Count(), Stopwatch.GetTimestamp());
            var since = Now;
            var seen = _last[project] = await ReadAsync(project, f => !now && decides?.Invoke(f) != true && IsUntouched(project, f), ct).ConfigureAwait(false);
            var folders = seen.Branches.Where(b => b.Facts.Worktree is not null).ToList();
            ServerLog.Log($"branches: looked at {project}: {folders.Count} folders, {folders.Count(b => b.Facts.FilesAt >= since)} of them read, {git.Started} git processes, {Stopwatch.GetElapsedTime(began).TotalMilliseconds:0} ms");
            return seen;
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Whether nothing says that the files of a worktree are others than when they were read. What only a person's hand changed there is seen
    /// when somebody asks for the list. One that would count as left over for its files alone is read: an agent is sent for that.
    /// </summary>
    private bool IsUntouched(string project, BranchFacts facts)
    {
        var workers = WorkersOf(project, facts);
        return workers.AtWork.Count == 0 && !_atWork.ContainsKey(facts.Worktree!) && !((workers.WorkedUntil ?? workers.LastAt) >= facts.FilesAt)
            && !(facts is { Commits: 0, Uncommitted: > 0 } && Now - facts.ChangedAt >= Quiet);
    }

    private async Task<ProjectBranches> ReadAsync(string project, Func<BranchFacts, bool> mayKeep, CancellationToken ct)
    {
        var branches = new List<BranchWork>();
        var dropped = new List<string>();
        string? problem = null;
        var requests = await RequestsOf(project, ct).ConfigureAwait(false);
        var (repositories, closed) = await RepositoriesAsync(project, ct).ConfigureAwait(false);
        var unread = closed is not null;
        if (closed is not null) problem = $"Git can't read the repository in {closed}";
        foreach (var (folder, repository) in repositories)
        {
            // Asked before the branches are: a drop that comes in meanwhile is not judged by a list made before it.
            var (pending, keptThere) = (drops.Pending(repository), drops.KeptThere(repository));
            // Compared with main as it is there now; where that can't be had, with the last one known, and it says so.
            if ((await main.ReadAsync(folder, null, ct).ConfigureAwait(false)).Error is { } stale) problem = stale;
            var (bases, unasked) = await BasesInAsync(project, folder, repository, requests, null, ct).ConfigureAwait(false);
            problem = unasked ?? problem;
            var read = await _reader.ReadAsync(folder, ct, bases: bases, mayKeep: mayKeep).ConfigureAwait(false);
            if (read.Error is { } error)
            {
                problem = error;
                // Without a main there is none that work could be missing from.
                unread |= error != BranchReader.NoMain;
            }
            else if (read.Cut) problem = $"The repository has more than {BranchReader.MaxBranches} branches; not all were read";
            // Gone by somebody else's hand, or gone on since: the drop is over, and does not take a branch that comes back later.
            if (read is { Error: null, Cut: false })
                foreach (var d in pending.Where(d => !read.Branches.Any(b => IsOf(d, b)))) drops.Gone(d);
            foreach (var facts in read.Branches)
            {
                if (DropOf(pending, facts) is not null)
                {
                    dropped.Add(facts.Name);
                    continue;
                }
                if (IsGivenUp(keptThere, facts)) continue;
                var (request, told) = RequestOf(requests, facts);
                var workers = WorkersOf(project, facts);
                if (facts.Worktree is { } tree)
                    if (workers.AtWork.Count > 0) _atWork[tree] = true;
                    else _atWork.TryRemove(tree, out _);
                // An agent can be at it for a day without a commit: it is quiet from when that agent left.
                var touched = workers.LastAt is { } at && at > facts.ChangedAt ? facts with { ChangedAt = at } : facts;
                branches.Add(new(facts, request, told, workers.Agent, BranchRule.Weigh(touched, request, workers.AtWork.Count > 0, Now, Quiet)));
            }
        }
        return new(project, Now, [.. branches.OrderByDescending(b => b.Standing).ThenBy(b => b.Facts.ChangedAt)], problem, dropped, unread);
    }

    /// <summary>The branch as it was dropped, or what is left of it on the remote.</summary>
    private static bool IsOf(BranchDrop drop, BranchFacts facts) =>
        drop.Branch == NameThere(facts) && (facts.Tip == drop.Tip || !facts.Local && facts.Tip == drop.Pushed);

    /// <summary>Given up at this very commit, with nothing added since: what came after is work of its own.</summary>
    private static BranchDrop? DropOf(IReadOnlyList<BranchDrop> pending, BranchFacts facts) =>
        facts.Uncommitted != 0 ? null : pending.FirstOrDefault(d => IsOf(d, facts));

    /// <summary>What the remote kept of a branch that was given up, as long as nobody pushes to it.</summary>
    private static bool IsGivenUp(IReadOnlyList<BranchDrop> keptThere, BranchFacts facts) => !facts.Local && keptThere.Any(d => IsOf(d, facts));

    /// <summary>
    /// Which of the named branches of one repository hold work that is not on main and was not dropped; for whoever would forget the last
    /// thing that names them. <c>Problem</c>: that could not be told.
    /// </summary>
    /// <param name="project">Whose base branches count; null: only main does.</param>
    public async Task<(IReadOnlyList<BranchFacts> Left, string? Problem)> LeftAsync(string? project, string folder, Func<string, bool> named, CancellationToken ct)
    {
        if (!IsRepository(folder)) return ([], null);
        if (await new GitRefs().Of(folder).RepositoryAsync(folder, ct).ConfigureAwait(false) is not { } common) return ([], "git can't read the repository");
        // One whose copy on the remote holds more than the branch here is listed twice, there as origin/name.
        var read = await ReadThemAsync(null).ConfigureAwait(false);
        // Its request may have been merged since the last look: asked only then, since GitHub can take its time.
        if (project is not null && read.Branches.Any(b => b.Commits is null or > 0) && await RequestsOf(project, ct).ConfigureAwait(false) is { } requests)
            read = await ReadThemAsync(requests).ConfigureAwait(false);
        // Without a main there is none that the work could be missing from.
        if (read.Error is { } error) return ([], error == BranchReader.NoMain ? null : error);
        var (pending, keptThere) = (drops.Pending(common), drops.KeptThere(common));
        return ([.. read.Branches.Where(b => (named(b.Name) || named(NameThere(b))) && b is not { Commits: 0, Uncommitted: 0 } && DropOf(pending, b) is null && !IsGivenUp(keptThere, b))], null);

        async Task<BranchReader.Read> ReadThemAsync(GitHubWork? heard) => await _reader.ReadAsync(folder, ct, n => named(n) || n.IndexOf('/') is > 0 and var slash && named(n[(slash + 1)..]),
            (await BasesInAsync(project, folder, common, heard, named, ct).ConfigureAwait(false)).Bases).ConfigureAwait(false);
    }

    /// <summary>
    /// What was committed in a folder since then and left there for something else: the branches that have it, whatever they are called now,
    /// and a commit that no branch has and that is not on main. <c>Any</c> is false where git keeps no record of it.
    /// </summary>
    /// <param name="baseBranch">Where that work ends, if not on main.</param>
    public async Task<(IReadOnlySet<string> Names, string? Loose, bool Any, string? Problem)> LeftBehindAsync(string folder, DateTime since, CancellationToken ct, string? baseBranch = null)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (await BranchReader.TrailAsync(folder, since, ct).ConfigureAwait(false) is not { } trail) return (names, null, true, "git can't tell what was committed in its folder");
        string? loose = null;
        var refs = new GitRefs();
        foreach (var (tip, on) in trail.Left.Distinct())
        {
            // On no branch, git writes down the whole commit.
            var detached = on is { Length: 40 or 64 } && on.All(char.IsAsciiHexDigitLower);
            if (on is not null && !detached) names.Add(on);
            if (await main.HasLandedAsync(folder, tip, ct, baseBranch, on is null || detached ? null : b => b == on, refs).ConfigureAwait(false)) continue;
            if (await refs.Of(folder).HoldersAsync(folder, tip, ct).ConfigureAwait(false) is not { } holders) return (names, null, true, "git can't tell which branch has a commit");
            names.UnionWith(holders.Select(h => h["refs/heads/".Length..]));
            // One that a branch had and has no more was amended, rebased or taken back there.
            if (detached && holders.Count == 0) loose ??= tip[..12];
        }
        return (names, loose, trail.Any, null);
    }

    /// <summary>
    /// The project's base branches that this one of its repositories has, as they are on the remote now; one that is gone there holds nothing for sure.
    /// With them, the branches that the pull requests of its branches go into. <c>Problem</c>: one could not be asked for, and counts as it was last seen.
    /// </summary>
    /// <param name="project">Null: only the pull requests say.</param>
    /// <param name="requests">What GitHub says now; null: what was heard before counts.</param>
    /// <param name="named">The branches that matter; null: all.</param>
    private async Task<(BaseBranches Bases, string? Problem)> BasesInAsync(string? project, string folder, string repository, GitHubWork? requests, Func<string, bool>? named, CancellationToken ct)
    {
        var requested = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (await BranchReader.NamesAsync(folder, ct).ConfigureAwait(false) is { } here)
        {
            main.Merged.Hear(repository, requests, here);
            foreach (var branch in here.Where(b => named?.Invoke(b) != false))
                if (main.Merged.IntoOf(repository, branch) is { Told: true } request) requested[branch] = request.Into;
        }
        var bases = (project is null ? BaseBranches.None : BasesOf(project)) with { Requested = requested };
        var gone = new List<string>();
        string? problem = null;
        foreach (var name in bases.All.Union(requested.Values.OfType<string>()))
        {
            var now = await main.ReadAsync(folder, null, ct, name).ConfigureAwait(false);
            if (now.NoBranch) gone.Add(name);
            else problem = now.Error ?? problem;
        }
        return (bases.Without(gone), problem);
    }

    private bool IsBase(string project, BranchFacts facts) => !facts.Detached && BasesOf(project).All.Contains(NameThere(facts));

    /// <summary>
    /// Each repository once, however many of its working trees the project lists: a folder of it, and its git folder. <c>Closed</c>: a folder
    /// that is a repository and that git did not open.
    /// </summary>
    private async Task<(List<(string Folder, string Repository)> Repositories, string? Closed)> RepositoriesAsync(string project, CancellationToken ct)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        string? closed = null;
        var refs = new GitRefs();
        foreach (var folder in FoldersOf(project).Where(IsRepository))
        {
            if (await refs.Of(folder).RepositoryAsync(folder, ct).ConfigureAwait(false) is { } common) found.TryAdd(common, folder);
            else closed = folder;
        }
        return ([.. found.Select(f => (f.Value, f.Key))], closed);
    }

    private static bool IsRepository(string folder) => Path.Exists(Path.Combine(folder, ".git"));

    /// <summary>Its name on the remote: one that differs from the branch here is listed as <c>origin/name</c>.</summary>
    internal static string NameThere(BranchFacts facts) =>
        !facts.Local && facts.Remote is { } r && facts.Name.StartsWith(r + "/", StringComparison.Ordinal) ? facts.Name[(r.Length + 1)..] : facts.Name;

    private static (BranchRequest? Request, bool Told) RequestOf(GitHubWork? work, BranchFacts facts)
    {
        if (work is null || work.State != GitHubWorkStates.Ok) return (null, work?.State == GitHubWorkStates.NotGitHub);
        var name = NameThere(facts);
        if (work.PullRequests.FirstOrDefault(p => !p.FromFork && p.Branch == name) is { } open)
            return (AsOpen(open), true);
        if (work.Merged.FirstOrDefault(p => !p.FromFork && p.Branch == name) is { } merged) return (new(merged.Number, "merged", null, null), true);
        return (null, !work.Partial && work.PullRequestsTotal <= work.PullRequests.Count);
    }

    private static BranchRequest AsOpen(GitHubPullRequest p) =>
        new(p.Number, "open", p.Url, DateTimeOffset.FromUnixTimeMilliseconds(p.UpdatedAt).UtcDateTime, p.Draft);

    /// <summary>
    /// The open request, a draft too, for one of these branches. <c>Unheard</c>: GitHub may answer later. A host without GitHub, or without a
    /// login for it, never will; there the commits alone say whether the work is on main.
    /// </summary>
    public async Task<(BranchRequest? Open, bool Unheard)> OpenRequestAsync(string project, Func<string, bool> named, CancellationToken ct)
    {
        var work = await RequestsOf(project, ct).ConfigureAwait(false);
        if (work is null or { State: GitHubWorkStates.Error or GitHubWorkStates.RateLimited }) return (null, true);
        if (work.PullRequests?.FirstOrDefault(p => !p.FromFork && named(p.Branch)) is { } open) return (AsOpen(open), false);
        // One that is not on a list that was cut short may be open all the same.
        return (null, work.State == GitHubWorkStates.Ok && (work.Partial || work.PullRequestsTotal > (work.PullRequests?.Count ?? 0)));
    }

    // ---- the two ways a branch goes -----------------------------------------------------------------------------------

    /// <summary>
    /// Removes what needs nobody any more: a branch whose work is finished, where nothing speaks against it (<see cref="JudgeAsync"/>), and
    /// one that was dropped while its folder was in use or its remote out of reach. With it go its worktree and its copy on the remote where
    /// it was pushed from here. Each only as it was judged: git refuses the removal of one that moved on since. First it ends what an earlier
    /// run was cut off in. Returns how many went.
    /// </summary>
    /// <param name="claim">What the backlog says of a merged branch, and of the item it was put down for, if any; null: it knows nothing about it.</param>
    public async Task<int> TidyAsync(string project, Func<BranchFacts, string?, BranchClaim?> claim, CancellationToken ct)
    {
        await _removing.WaitAsync(ct).ConfigureAwait(false);
        try { return await TidyAloneAsync(project, claim, ct).ConfigureAwait(false); }
        finally { _removing.Release(); }
    }

    private async Task<int> TidyAloneAsync(string project, Func<BranchFacts, string?, BranchClaim?> claim, CancellationToken ct)
    {
        var gone = 0;
        var found = new List<MergedFinding>();
        foreach (var (folder, repository) in (await RepositoriesAsync(project, ct).ConfigureAwait(false)).Repositories)
        {
            gone += await FinishAsync(folder, repository, ct).ConfigureAwait(false);
            var pending = drops.Pending(repository);
            var requests = await RequestsOf(project, ct).ConfigureAwait(false);
            // The files of those that may go, as they are now; the others stay whatever theirs are.
            var read = await _reader.ReadAsync(folder, ct, bases: (await BasesInAsync(project, folder, repository, null, null, ct).ConfigureAwait(false)).Bases,
                filesOf: f => pending.Any(d => IsOf(d, f)) || Merged.Mode != HostDutyMode.Off && f.Commits == 0 && ClaimOn(repository, f, claim) is { Verdict: MergedVerdict.Due }).ConfigureAwait(false);
            string? stashes = null;
            foreach (var facts in read.Branches)
            {
                var drop = DropOf(pending, facts);
                if (drop is null)
                {
                    if (facts.Commits != 0 || Merged.Mode == HostDutyMode.Off) continue;
                    stashes ??= await StashesAsync(folder, ct).ConfigureAwait(false);
                    if (await JudgeAsync(project, folder, repository, facts, requests, claim, stashes, ct).ConfigureAwait(false) is not { } finding) continue;
                    if (finding.Verdict == MergedVerdict.Due && Merged.Acts)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (IsAway(repository, facts.Remote)) finding = finding with { Why = "it goes once its remote answers" };
                        else if (!Merged.TakeRoom()) finding = finding with { Why = "it goes with the next run: this one took as many as it may" };
                        else
                        {
                            using var held = finding.Hold?.Invoke();
                            var kept = finding.Hold is not null && held is null ? "its item has just gone on"
                                : await TakeMergedAsync(project, folder, repository, facts, read.Main!, finding.Why, ct).ConfigureAwait(false);
                            if (kept is null)
                            {
                                gone++;
                                continue;
                            }
                            finding = finding with { Verdict = MergedVerdict.Stays, Why = kept };
                        }
                    }
                    found.Add(finding);
                    continue;
                }
                if (WorkersOf(project, facts).InUse || IsBase(project, facts) || IsAway(repository, facts.Remote)) continue;
                // Days can lie between the drop and this: its copy is looked at again before the last other one goes.
                if (facts.Commits != 0 && !await IsWholeAsync(folder, drops.BundleFor(drop.Id), drop.Tip, ct).ConfigureAwait(false)
                    && !(facts.Tip == drop.Tip && await BundleAsync(folder, facts, read.Main!, drops.BundleFor(drop.Id), ct).ConfigureAwait(false)))
                {
                    ServerLog.Log($"branches: {facts.Name} stays: no copy of it can be kept");
                    continue;
                }
                ct.ThrowIfCancellationRequested();
                if (await RemoveAsync(project, folder, repository, facts, ct, copyStays: () => drop = drop! with { CopyStays = true }).ConfigureAwait(false) is { } left) ServerLog.Log($"branches: {facts.Name} stays: {left}");
                else
                {
                    drops.Gone(drop);
                    gone++;
                }
            }
        }
        Merged.Saw(project, found);
        return gone;
    }

    internal enum DropOutcome { Done, Later, NotFound, Changed, AtWork, OwnFolder, IsBase, NotSaved }

    /// <summary>
    /// Gives a branch up, for a reason somebody states. Its commits, and one with the files nobody committed, are put in a bundle, that is
    /// checked, and the drop goes on record; only then is anything removed. A failure on the way leaves all of it where it was.
    /// <c>Later</c>: it is dropped, and what could not go now (<see cref="TidyAsync"/>) goes with a later look.
    /// </summary>
    /// <param name="tip">The commit whoever drops it has seen: work added since is not dropped unseen.</param>
    /// <param name="caller">The terminal that asks: an agent may give up its own branch, but not one another works on.</param>
    public async Task<(DropOutcome Outcome, BranchDrop? Drop)> DropAsync(string project, string branch, string tip, string reason, string by, string? caller, CancellationToken ct)
    {
        foreach (var (folder, repository) in (await RepositoriesAsync(project, ct).ConfigureAwait(false)).Repositories)
        {
            var read = await _reader.ReadAsync(folder, ct, n => n == branch, (await BasesInAsync(project, folder, repository, null, null, ct).ConfigureAwait(false)).Bases).ConfigureAwait(false);
            if (read.Branches.FirstOrDefault(b => b.Name == branch) is not { } facts) continue;
            if (facts.Tip != tip) return (DropOutcome.Changed, null);
            // Other work starts from it, and what was merged into it may be nowhere else.
            if (IsBase(project, facts)) return (DropOutcome.IsBase, null);
            var workers = WorkersOf(project, facts);
            if (workers.AtWork.Any(p => p != caller)) return (DropOutcome.AtWork, null);
            // The project's own folder can't go, and main can't either.
            if (facts.Worktree is { } own && !await IsLinkedAsync(own, ct).ConfigureAwait(false)) return (DropOutcome.OwnFolder, null);
            if (facts is { Uncommitted: not 0, Worktree: { } tree })
            {
                var add = await RepositoryGit.RunAsync(tree, ["add", "--all"], ct).ConfigureAwait(false);
                // Of a repository inside this one git keeps the name of a commit, and none of its files.
                var staged = await RepositoryGit.ReadAsync(tree, ["diff", "--cached", "--raw", "--no-renames", "HEAD"], ct).ConfigureAwait(false);
                if (staged is not { ExitCode: 0, TimedOut: false, Truncated: false } || staged.Stdout.Split('\n').Any(l => l.Split(' ') is [_, "160000", ..]))
                {
                    await RepositoryGit.RunAsync(tree, ["reset", "--quiet"], ct).ConfigureAwait(false);
                    return (DropOutcome.NotSaved, null);
                }
                var saved = add.ExitCode != 0 ? add : await RepositoryGit.RunAsync(tree, ["-c", "user.name=BeagleTerm", "-c", "user.email=beagleterm@localhost", "-c", "commit.gpgsign=false",
                    "commit", "--quiet", "--no-verify", "--allow-empty", "-m", "Files nobody had committed when the branch was dropped"], ct).ConfigureAwait(false);
                if (saved.ExitCode != 0 || (await RepositoryGit.CommitAsync(tree, "HEAD", ct).ConfigureAwait(false)).Sha is not { } with) return (DropOutcome.NotSaved, null);
                facts = facts with { Tip = with, Commits = null };
            }
            var name = NameThere(facts);
            var id = BranchDrops.IdOf(repository, name, facts.Tip);
            string? bundle = null;
            if (facts.Commits != 0)
            {
                bundle = drops.BundleFor(id);
                if (!await BundleAsync(folder, facts, read.Main!, bundle, ct).ConfigureAwait(false)) return (DropOutcome.NotSaved, null);
            }
            var pushed = PushedOf(folder, facts) is { } copy ? await copy.SeenAsync(ct).ConfigureAwait(false) : null;
            if (pushed is not null && !await RepositoryGit.HoldsAsync(folder, facts.Tip, pushed, ct).ConfigureAwait(false)) pushed = null;
            var drop = new BranchDrop(id, project, repository, name, facts.Tip, reason, by, Now, bundle is null ? null : Path.GetFileName(bundle), pushed) { Worktree = facts.Worktree, Remote = facts.Remote };
            try { drops.Write(drop); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServerLog.Log($"branches: dropping {name} could not be put on record ({ex.GetType().Name}); nothing was removed");
                return (DropOutcome.NotSaved, null);
            }
            ServerLog.Log($"branches: {name} at {facts.Tip[..12]} was dropped by {by}");
            if (await RemoveAsync(project, folder, repository, facts, ct, copyStays: () => drop = drop with { CopyStays = true }).ConfigureAwait(false) is not { } left) return (DropOutcome.Done, drops.Gone(drop));
            // Somebody waits for this one: the next look tries again at once.
            if (facts.Remote is { } asked) _away.TryRemove((repository, asked), out _);
            ServerLog.Log($"branches: {name} was dropped, and goes later: {left}");
            return (DropOutcome.Later, drop);
        }
        return (DropOutcome.NotFound, null);
    }

    /// <summary>The branch's commits that main does not have, in one file, and whether git can read them back from it.</summary>
    private async Task<bool> BundleAsync(string folder, BranchFacts facts, string mainNow, string path, CancellationToken ct)
    {
        try { drops.MakeFolder(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        // A bundle holds names, so a commit without a branch goes in as its worktree's HEAD.
        var (at, name) = facts.Detached ? (facts.Worktree!, "HEAD") : (folder, facts.Local ? "refs/heads/" + facts.Name : $"refs/remotes/{facts.Remote}/{NameThere(facts)}");
        var made = await RepositoryGit.RunAsync(at, ["bundle", "create", "--quiet", path, name, "--not", mainNow], ct).ConfigureAwait(false);
        return made is { ExitCode: 0, TimedOut: false } && await IsWholeAsync(at, path, facts.Tip, ct).ConfigureAwait(false);
    }

    /// <summary>Whether git can read the commit back from a bundle.</summary>
    private static async Task<bool> IsWholeAsync(string folder, string path, string tip, CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        var whole = await RepositoryGit.RunAsync(folder, ["bundle", "verify", "--quiet", path], ct).ConfigureAwait(false);
        var heads = await RepositoryGit.RunAsync(folder, ["bundle", "list-heads", path], ct).ConfigureAwait(false);
        return whole is { ExitCode: 0, TimedOut: false } && heads.ExitCode == 0 && heads.Stdout.StartsWith(tip + " ", StringComparison.Ordinal);
    }

    /// <summary>Its worktree, the branch and its copy on the remote, in this order; what is left, in words, when one of them stayed.</summary>
    /// <param name="ct">Ends only what waits for the remote.</param>
    /// <param name="whyFolderStays">Asked of the worktree once more when it is set aside.</param>
    /// <param name="copyStays">Told when the remote keeps its copy for good.</param>
    private async Task<string?> RemoveAsync(string project, string folder, string repository, BranchFacts facts, CancellationToken ct, Func<string, Task<string?>>? whyFolderStays = null, Action? copyStays = null)
    {
        // Asked now: the copy took a while to make, and somebody can have come since.
        if (WorkersOf(project, facts).InUse) return "somebody has its folder open";
        if (facts.Local && Lifetimes?.WhyKept(Thing.Branch(repository, facts.Name)) is { } wanted) return wanted;
        if (facts.Worktree is { } tree && Directory.Exists(tree))
        {
            if (Lifetimes?.WhyKept(Thing.Worktree(tree)) is { } needed) return needed;
            if (!await IsLinkedAsync(tree, CancellationToken.None).ConfigureAwait(false)) return "it is checked out in the project's own folder";
            if ((await RepositoryGit.CommitAsync(tree, "HEAD", CancellationToken.None).ConfigureAwait(false)).Sha != facts.Tip) return "something was committed there since";
        }
        var removal = new WorktreeRemoval(repository) { Path = facts.Worktree, Branch = facts.Local ? facts.Name : null, Tip = facts.Tip, Pushed = PushedOf(folder, facts), WhyKept = whyFolderStays };
        // The repository was read a while ago: somebody can have switched to it in another folder.
        if (facts.Local && await removal.IsCheckedOutAsync(facts.Worktree).ConfigureAwait(false)) return "it is checked out in another folder";
        var left = await removal.RemoveAsync(Lifetimes?.Store, ct).ConfigureAwait(false);
        if (left is { Step: RemovalStep.Pushed }) NotAnswered(repository, facts.Remote);
        if (left is { Step: RemovalStep.Copy }) copyStays?.Invoke();
        return left?.Step switch
        {
            null or RemovalStep.Copy => null,
            RemovalStep.Worktree => "its worktree could not be removed",
            RemovalStep.Branch => "the branch moved on, or is checked out, and was kept",
            RemovalStep.Files => "some files of its worktree could not be deleted",
            _ => "its copy on the remote could not be removed",
        };
    }

    /// <summary>How long a remote that did not answer is left alone: each ask can take minutes, and other branches wait for it.</summary>
    internal static readonly TimeSpan AwayFor = TimeSpan.FromMinutes(10);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Repository, string Remote), DateTime> _away = new();

    private void NotAnswered(string repository, string? remote)
    {
        if (remote is not null) _away[(repository, remote)] = Now;
    }

    private bool IsAway(string repository, string? remote) => remote is not null && _away.TryGetValue((repository, remote), out var since) && Now - since < AwayFor;

    private static PushedCopy? PushedOf(string folder, BranchFacts facts) => facts.Remote is { } remote ? new(folder, remote, NameThere(facts)) : null;

    /// <summary>A worktree that was added to a repository, not the folder the repository itself is in.</summary>
    private static async Task<bool> IsLinkedAsync(string folder, CancellationToken ct)
    {
        var r = await RepositoryGit.ReadAsync(folder, ["rev-parse", "--path-format=absolute", "--git-dir", "--git-common-dir"], ct).ConfigureAwait(false);
        return r.ExitCode == 0 && r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries) is [var own, var common] && own.Trim() != common.Trim();
    }
}
