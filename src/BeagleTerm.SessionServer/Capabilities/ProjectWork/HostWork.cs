using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Projects;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// The work of this host's projects, from the one read of each repository and tracker that every answer shares
/// (<c>project.work</c>, <c>project.attention</c>, <c>project.overview</c>), and from what the host itself knows at the moment
/// it is asked.
/// </summary>
internal sealed class HostWork(IGitHubCli? cli = null, TimeProvider? time = null, IWorktrackCli? worktrack = null)
{
    public TimeProvider Time { get; } = time ?? TimeProvider.System;
    public GitHubRepos GitHub { get; } = new(cli ?? new GitHubCli(), time);
    public WorktrackTasks Tasks { get; } = new(worktrack ?? new WorktrackCli(), time);

    /// <summary>The projects this host lists (<see cref="ProjectOffer"/>), the same for every answer; wired by the daemon.</summary>
    internal Func<IReadOnlyList<ProjectEntry>> Projects { get; init; } = () => [];
    /// <summary>Has the registry look again at which projects are worth listing, if it is time; the task ends with it.</summary>
    internal Func<Task> Review { get; init; } = () => Task.CompletedTask;
    /// <summary>Every live terminal of this host and where it stands, its repository in error where that did not answer; wired by the daemon.</summary>
    internal Func<CancellationToken, Task<IReadOnlyList<(LiveTerminal Terminal, ProjectRef? Project, RepoIdentity Repo)>>> Everywhere { get; init; } =
        _ => Task.FromResult<IReadOnlyList<(LiveTerminal, ProjectRef?, RepoIdentity)>>([]);
    /// <summary>All terminals that run on this host, with the agent in each now; wired by the daemon.</summary>
    internal Func<IReadOnlyDictionary<string, string?>> Live { get; init; } = () => new Dictionary<string, string?>();
    /// <summary>What asks for somebody now, given where every terminal stands; wired by the daemon.</summary>
    internal Func<IReadOnlyList<(LiveTerminal Terminal, ProjectRef? Project, RepoIdentity Repo)>, NeedsYou.Facts> Asking { get; init; } = _ => new([], [], []);
    /// <summary>The backlog items on this host; wired by the daemon.</summary>
    internal Func<IReadOnlyList<BacklogItem>> Items { get; init; } = () => [];
    /// <summary>Who was seen on which branch; the daemon opens the kept one.</summary>
    internal WorkSightings Sightings { get; init; } = new(null);

    /// <summary>How long a terminal has waited for the user since this daemon watches it, and which watch that is: a later one has a higher number. Null when it does not. Wired by the daemon.</summary>
    internal Func<string, (long Start, long Ms)?> Waited { get; init; } = _ => null;
    /// <summary>The user's goals on this host; the daemon opens the kept ones.</summary>
    internal GoalStore Goals { get; init; } = new(null);
    /// <summary>The threads whose agent is stopped until their next message, and those starting again; wired by the daemon.</summary>
    internal Func<IReadOnlyCollection<string>> Resting { get; init; } = () => [];
    private readonly WorkWaits _waits = new();
    internal BranchStarts Starts { get; init; } = new(time);
    /// <summary>The zone the user reads times in; wired by the daemon.</summary>
    internal Func<TimeZoneInfo> Zone { get; init; } = () => TimeZoneInfo.Utc;

    /// <summary>A project at the moment of the answer.</summary>
    /// <param name="GitHub">The read its pieces are from; null when there was none yet.</param>
    /// <param name="Tasks">Likewise.</param>
    internal sealed record Project(ProjectEntry Entry, GitHubWork? GitHub, TrackedTasks? Tasks, IReadOnlyList<BacklogItem> Items, IReadOnlyList<WorkPiece> Pieces)
    {
        /// <summary>When each of its branches was last merged, as far as that is known.</summary>
        public IReadOnlyDictionary<string, long> Merges { get; init; } = new Dictionary<string, long>();

        /// <summary>More pull requests are open than the read holds: what is counted from them is the least there is.</summary>
        public bool PullRequestsCut => GitHub is { } g && (g.Partial || g.PullRequestsTotal > g.PullRequests.Count);
    }

    /// <summary>Everything one answer says, about one moment.</summary>
    /// <param name="At">Epoch ms.</param>
    /// <param name="NeedsYou">What waits for the user on the whole host, whichever projects were asked about.</param>
    /// <param name="ForAgents">What an agent can take on in the projects asked about, and in the host's terminals and notices.</param>
    /// <param name="Zone">The reader's.</param>
    /// <param name="Waited">By terminal, how long at least it has waited for the user on the branch it is on now, where that is known.</param>
    /// <param name="Starts">By project key and branch, what is known of when the work on a branch without a pull request began.</param>
    /// <param name="Goals">What the user put pieces under; nothing where the answer shows no pieces.</param>
    /// <param name="NotRead">How many of the projects have a GitHub repository whose last read did not succeed, or never ran.</param>
    internal sealed record Moment(long At, IReadOnlyList<Project> Projects, IReadOnlyList<AttentionItem> NeedsYou, IReadOnlyList<AttentionItem> ForAgents,
        int NotRead, IReadOnlyList<LiveTerminal> Terminals, TimeZoneInfo Zone, IReadOnlyDictionary<string, long> Waited,
        IReadOnlyDictionary<(string Project, string Branch), BranchStarts.Start> Starts, GoalStore.Held Goals)
    {
        /// <summary>The start of one of its branches is being read or in line for it, so a later ask may know more.</summary>
        public bool IsReadingStarts(ProjectEntry project) => Starts.Any(s => s.Key.Project == project.Key && s.Value.Coming);

        /// <summary>Terminals of which nobody can say now where they stand.</summary>
        public int NotPlaced { get; init; }

        /// <summary>
        /// What waits for the user in a project: what stands in it, and what waits in a terminal that is on one of its pieces, wherever
        /// that terminal is now. So a piece that waits for the user (<see cref="WorkStages"/>) is one that is counted here.
        /// </summary>
        public IReadOnlyList<AttentionItem> NeedsYouIn(Project project)
        {
            var on = project.Pieces.SelectMany(p => p.Terminals).Select(t => t.ProcessId).ToHashSet(StringComparer.Ordinal);
            return [.. NeedsYou.Where(i => i.Key == project.Entry.Key || (i.Owner is { } owner && on.Contains(owner.ProcessId)))];
        }

        /// <summary>A project's pieces, or the first of them, with how far each is, when it is likely to merge and whether it is late.</summary>
        public IReadOnlyList<WorkPiece> Pieces(Project of, int max = int.MaxValue)
        {
            var github = of.GitHub ?? Unread;
            IReadOnlyList<WorkPiece> pieces = of.Pieces.Count <= max ? of.Pieces : [.. of.Pieces.Take(max)];
            pieces = LateWork.With(FinishTimes.With(GoalRules.With(pieces, of.Entry.Key, Goals), github, of.Merges, At), github, b => Starts.TryGetValue((of.Entry.Key, b), out var start) ? start : null,
                of.Merges, Zone, id => Waited.TryGetValue(id, out var ms) ? ms : null, At);
            return WorkStages.With(pieces, github, of.Items, Terminals, NeedsYou, At);
        }
    }

    private static readonly GitHubWork Unread = new("unread");
    private static readonly TrackedTasks NoTasks = new("unread");

    /// <summary>The projects as last read, without asking GitHub or a tracker.</summary>
    /// <param name="pieces">False for an answer that shows no pieces: nothing is read that only they need.</param>
    public Task<Moment> NowAsync(IReadOnlyList<ProjectEntry> projects, CancellationToken ct, bool pieces = true) =>
        NowAsync(projects, p => (GitHub.Peek(p.OriginUrl), Tasks.Peek(p.OriginUrl)), pieces, ct);

    /// <summary>The project with what was just read of it.</summary>
    public Task<Moment> NowAsync(ProjectEntry project, GitHubWork github, TrackedTasks tasks, CancellationToken ct) =>
        NowAsync([project], _ => (github, tasks), pieces: true, ct);

    private async Task<Moment> NowAsync(IReadOnlyList<ProjectEntry> projects, Func<ProjectEntry, (GitHubWork?, TrackedTasks?)> read, bool pieces, CancellationToken ct)
    {
        // The terminals first, since they take a moment; the rest is at hand, so that all of it is about now.
        var everywhere = await Everywhere(ct).ConfigureAwait(false);
        // Each read once: one that ends meanwhile would have half an answer say the old and half the new.
        var reads = projects.Select(p =>
        {
            var (github, tasks) = read(p);
            return new Reads(p, github, tasks, Sightings.Merges(p.Key, github is null ? new Dictionary<string, long>() : LateWork.MergedBranches(github)));
        }).ToList();
        var starts = pieces ? StartsOf(reads, everywhere) : [];
        var items = Items().ToLookup(i => i.Project, StringComparer.Ordinal);
        // In this order: a thread that woke since the terminals were listed is in one of the two.
        var resting = Resting();
        var live = Live();
        // Also for an answer without pieces: whose pull request it is that waits follows from them.
        var held = Goals.Read();
        var corrected = held.Corrections.ToLookup(c => c.Project, StringComparer.Ordinal);
        var works = new List<Project>(projects.Count);
        var notRead = 0;
        foreach (var (project, github, tasks, merges) in reads)
        {
            // What an earlier read found is still listed, with its age; it does not make up for a read that failed since.
            if (github?.State is not (GitHubWorkStates.Ok or GitHubWorkStates.NotGitHub)) notRead++;
            var mine = items[project.Key].ToList();
            var placed = Placed(everywhere, project.Key, mine);
            foreach (var at in placed.Where(t => !t.Elsewhere && !t.Terminal.PlacedEarlier)) Sightings.Record(at.Terminal, project.Key, at.Repo.Branch);
            works.Add(new(project, github, tasks, mine, WorkPieces.Build(github ?? Unread, tasks ?? NoTasks, placed, mine, Sightings.Of(project.Key), live, [.. corrected[project.Key]])) { Merges = merges });
        }
        var goals = pieces ? held : GoalStore.Held.Nothing;
        Goals.Moved([.. works.SelectMany(w => GoalRules.Moves(w.Pieces, w.Entry.Key, goals))]);
        // Decided over the whole host, so a wait is one wait whichever project asks.
        var (user, agents) = NeedsYou.Decide(Asking(everywhere),
            [.. works.Where(w => w.GitHub is not null).Select(w => new NeedsYou.Work(w.Entry.Key, w.Entry.Name, w.GitHub!, w.Pieces))]);
        var waited = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (terminal, project, repo) in everywhere)
            if (!terminal.PlacedEarlier && Look(terminal, project, repo) is { } ms) waited[terminal.ProcessId] = ms;
        _waits.Retain(everywhere.Select(t => t.Terminal.ProcessId).Concat(live.Keys).ToHashSet(StringComparer.Ordinal), resting);
        return new Moment(Time.GetUtcNow().ToUnixTimeMilliseconds(), works, user, agents, notRead, [.. everywhere.Select(t => t.Terminal)], Zone(), waited, starts, goals)
        {
            NotPlaced = everywhere.Count(t => t.Project is null && t.Repo.State == RepoIdentityStates.Error),
        };
    }

    private sealed record Reads(ProjectEntry Project, GitHubWork? GitHub, TrackedTasks? Tasks, IReadOnlyDictionary<string, long> Merges);

    /// <summary>What is known of when the branches without a pull request began, where that says something: there is a usual time to compare it with, or the name was merged before.</summary>
    private Dictionary<(string Project, string Branch), BranchStarts.Start> StartsOf(IReadOnlyList<Reads> reads,
        IReadOnlyList<(LiveTerminal Terminal, ProjectRef? Project, RepoIdentity Repo)> everywhere)
    {
        var items = Items().Where(i => i.IsActive).ToLookup(i => i.Project, StringComparer.Ordinal);
        var asked = new Dictionary<(string Project, string Branch), BranchStarts.Branch>();
        foreach (var (project, read, _, merged) in reads)
        {
            if (read is not { DefaultBranch: { } shared } github) continue;
            var compares = FinishTimes.Usual(github) is not null;
            var others = github.PullRequests.Where(p => !p.FromFork).Select(p => p.Branch).Append(shared).ToHashSet(StringComparer.Ordinal);
            var here = everywhere.Where(t => t.Project?.Key == project.Key && !t.Repo.Detached).Select(t => (t.Repo.Root, t.Repo.Branch))
                .Concat(items[project.Key].Where(i => i.Worktree is not null).Select(i => ((string?)i.Worktree!.Path, (string?)i.Worktree.Branch)));
            foreach (var (root, branch) in here)
                if (root is { Length: > 0 } && branch is { Length: > 0 } && !others.Contains(branch) && (compares || merged.ContainsKey(branch)))
                    asked.TryAdd((project.Key, branch), new BranchStarts.Branch(root, branch, shared, merged.TryGetValue(branch, out var at) ? at : null));
        }
        var known = Starts.Of(asked.Values);
        return asked.ToDictionary(a => a.Key, a => known[a.Value]);
    }

    /// <summary>An agent took a prompt or ended a turn, standing here; nulls where that is in no project, or could not be read.</summary>
    public void Stood(LiveTerminal terminal, ProjectRef? project, RepoIdentity? repo)
    {
        if (project is not null) Sightings.Record(terminal, project.Key, repo?.Branch);
        Look(terminal, project, repo);
    }

    private long? Look(LiveTerminal terminal, ProjectRef? project, RepoIdentity? repo) =>
        _waits.Look(terminal.ProcessId, project?.Key, repo is { Detached: false } ? repo.Branch : null, terminal.Agent, Waited(terminal.ProcessId));

    /// <summary>A project's terminals, and those its running backlog items started that stand elsewhere now.</summary>
    internal static IReadOnlyList<PlacedTerminal> Placed(IReadOnlyList<(LiveTerminal Terminal, ProjectRef? Project, RepoIdentity Repo)> everywhere,
        string key, IReadOnlyList<BacklogItem> items)
    {
        var started = items.Where(i => i.IsActive).Select(i => i.ProcessId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return [.. everywhere.Where(t => t.Project?.Key == key || started.Contains(t.Terminal.ProcessId))
            .Select(t => new PlacedTerminal(t.Terminal, t.Repo, Elsewhere: t.Project?.Key != key))];
    }
}
