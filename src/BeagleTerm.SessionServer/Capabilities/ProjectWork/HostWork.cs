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

    /// <summary>A project at the moment of the answer.</summary>
    /// <param name="GitHub">The read its pieces are from; null when there was none yet.</param>
    /// <param name="Tasks">Likewise.</param>
    internal sealed record Project(ProjectEntry Entry, GitHubWork? GitHub, TrackedTasks? Tasks, IReadOnlyList<BacklogItem> Items, IReadOnlyList<WorkPiece> Pieces)
    {
        /// <summary>More pull requests are open than the read holds: what is counted from them is the least there is.</summary>
        public bool PullRequestsCut => GitHub is { } g && (g.Partial || g.PullRequestsTotal > g.PullRequests.Count);
    }

    /// <summary>Everything one answer says, about one moment.</summary>
    /// <param name="At">Epoch ms.</param>
    /// <param name="NeedsYou">What waits for the user on the whole host, whichever projects were asked about.</param>
    /// <param name="ForAgents">What an agent can take on in the projects asked about, and in the host's terminals and notices.</param>
    /// <param name="NotRead">How many of the projects have a GitHub repository whose last read did not succeed, or never ran.</param>
    internal sealed record Moment(long At, IReadOnlyList<Project> Projects, IReadOnlyList<AttentionItem> NeedsYou, IReadOnlyList<AttentionItem> ForAgents,
        int NotRead, IReadOnlyList<LiveTerminal> Terminals)
    {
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

        /// <summary>A project's pieces, or the first of them, with how far each is and when it is likely to merge.</summary>
        public IReadOnlyList<WorkPiece> Pieces(Project of, int max = int.MaxValue)
        {
            var github = of.GitHub ?? Unread;
            IReadOnlyList<WorkPiece> pieces = of.Pieces.Count <= max ? of.Pieces : [.. of.Pieces.Take(max)];
            return WorkStages.With(FinishTimes.With(pieces, github, At), github, of.Items, Terminals, NeedsYou, At);
        }
    }

    private static readonly GitHubWork Unread = new("unread");
    private static readonly TrackedTasks NoTasks = new("unread");

    /// <summary>The projects as last read, without asking GitHub or a tracker.</summary>
    public Task<Moment> NowAsync(IReadOnlyList<ProjectEntry> projects, CancellationToken ct) =>
        NowAsync(projects, p => (GitHub.Peek(p.OriginUrl), Tasks.Peek(p.OriginUrl)), ct);

    /// <summary>The project with what was just read of it.</summary>
    public Task<Moment> NowAsync(ProjectEntry project, GitHubWork github, TrackedTasks tasks, CancellationToken ct) =>
        NowAsync([project], _ => (github, tasks), ct);

    private async Task<Moment> NowAsync(IReadOnlyList<ProjectEntry> projects, Func<ProjectEntry, (GitHubWork?, TrackedTasks?)> read, CancellationToken ct)
    {
        // The terminals first, since placing them takes a moment; the rest is at hand, so that all of it is about now.
        var everywhere = await Everywhere(ct).ConfigureAwait(false);
        var items = Items().ToLookup(i => i.Project, StringComparer.Ordinal);
        var live = Live();
        var works = new List<Project>(projects.Count);
        var notRead = 0;
        foreach (var project in projects)
        {
            var (github, tasks) = read(project);
            // What an earlier read found is still listed, with its age; it does not make up for a read that failed since.
            if (github?.State is not (GitHubWorkStates.Ok or GitHubWorkStates.NotGitHub)) notRead++;
            var mine = items[project.Key].ToList();
            var placed = Placed(everywhere, project.Key, mine);
            foreach (var at in placed.Where(t => !t.Elsewhere && !t.Terminal.PlacedEarlier)) Sightings.Record(at.Terminal, project.Key, at.Repo.Branch);
            works.Add(new(project, github, tasks, mine, WorkPieces.Build(github ?? Unread, tasks ?? NoTasks, placed, mine, Sightings.Of(project.Key), live)));
        }
        // Decided over the whole host, so a wait is one wait whichever project asks.
        var (user, agents) = NeedsYou.Decide(Asking(everywhere),
            [.. works.Where(w => w.GitHub is not null).Select(w => new NeedsYou.Work(w.Entry.Key, w.Entry.Name, w.GitHub!, w.Pieces))]);
        return new Moment(Time.GetUtcNow().ToUnixTimeMilliseconds(), works, user, agents, notRead, [.. everywhere.Select(t => t.Terminal)])
        {
            NotPlaced = everywhere.Count(t => t.Project is null && t.Repo.State == RepoIdentityStates.Error),
        };
    }

    /// <summary>A project's terminals, and those its running backlog items started that stand elsewhere now.</summary>
    internal static IReadOnlyList<PlacedTerminal> Placed(IReadOnlyList<(LiveTerminal Terminal, ProjectRef? Project, RepoIdentity Repo)> everywhere,
        string key, IReadOnlyList<BacklogItem> items)
    {
        var started = items.Where(i => i.IsActive).Select(i => i.ProcessId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return [.. everywhere.Where(t => t.Project?.Key == key || started.Contains(t.Terminal.ProcessId))
            .Select(t => new PlacedTerminal(t.Terminal, t.Repo, Elsewhere: t.Project?.Key != key))];
    }
}
