using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities.ProjectView;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>A live terminal and the working tree it stands in.</summary>
/// <param name="Elsewhere">It stands outside the project; only a backlog item of the project brings it in.</param>
internal sealed record PlacedTerminal(LiveTerminal Terminal, RepoIdentity Repo, bool Elsewhere = false);

/// <summary>
/// Which of a project's pull requests, terminals, backlog items, issues and tasks are one piece of work. Pure, and the
/// one owner of the question. It joins only what a fact proves and never by likeness of names or times:
/// <list type="bullet">
/// <item>a branch other than the shared one joins its open pull requests and the terminals that have it checked out;</item>
/// <item>the terminal the backlog started joins its item, wherever that terminal stands now;</item>
/// <item>an agent seen on a branch stays named with it after it has gone (<see cref="WorkSightings"/>);</item>
/// <item>a pull request brings the issues it closes, a backlog item the task it was imported from.</item>
/// </list>
/// The default branch joins nothing: several agents on it are several pieces. A plain shell is no work by itself.
/// Over all of that goes what the user corrected (<see cref="WorkCorrection"/>).
/// </summary>
internal static partial class WorkPieces
{
    internal const int MaxPieces = 200;
    internal const int MaxEarlier = 10;

    private sealed class Draft(string id, string? branch)
    {
        public string Id { get; } = id;
        public string? Branch { get; } = branch;
        public List<GitHubPullRequest> PullRequests { get; } = [];
        public List<(PlacedTerminal At, string By)> Terminals { get; } = [];
        public List<(BacklogItem Item, string By)> Items { get; } = [];
        /// <summary>The pull requests that are here by the user's word, as parts.</summary>
        public HashSet<string> ByUser { get; } = new(StringComparer.Ordinal);
    }

    /// <param name="github">The last read; its lists may be old or empty.</param>
    /// <param name="terminals">The project's live terminals on this host, and those its active items started that stand elsewhere.</param>
    /// <param name="items">The project's backlog on this host.</param>
    /// <param name="sightings">Which agents were seen on which of the project's branches, the last seen first.</param>
    /// <param name="live">All terminals that run on this host, with the agent in each now.</param>
    /// <param name="corrections">What the user corrected in this project.</param>
    internal static IReadOnlyList<WorkPiece> Build(GitHubWork github, TrackedTasks tasks, IReadOnlyList<PlacedTerminal> terminals,
        IReadOnlyList<BacklogItem> items, IReadOnlyList<WorkSighting>? sightings = null, IReadOnlyDictionary<string, string?>? live = null,
        IReadOnlyList<WorkCorrection>? corrections = null)
    {
        var drafts = new Dictionary<string, Draft>(StringComparer.Ordinal);
        Draft Of(string id, string? branch = null) =>
            drafts.TryGetValue(id, out var d) ? d : drafts[id] = new Draft(id, branch);
        Draft OnBranch(string branch) => Of("branch:" + branch, branch);

        var active = items.Where(i => i.IsActive).ToList();
        var opened = github.PullRequests.Where(p => !p.FromFork).Select(p => p.Branch).ToHashSet(StringComparer.Ordinal);
        var worktrees = active.Select(i => i.Worktree).OfType<BacklogWorktree>().Select(w => (w.Path, w.Branch)).ToHashSet();

        foreach (var pr in github.PullRequests)
            (pr.FromFork || pr.Branch.Length == 0 || pr.Branch == github.DefaultBranch ? Of($"pr:{pr.Number}") : OnBranch(pr.Branch))
                .PullRequests.Add(pr);

        // Without a default branch from GitHub, any branch may be the shared one, in a linked worktree too: it joins nothing
        // unless a pull request is open from it or the backlog made this worktree for it.
        string? Own(RepoIdentity repo) => repo.Detached || repo.Branch is not { Length: > 0 } branch ? null
            : github.DefaultBranch is { } shared ? branch == shared ? null : branch
            : opened.Contains(branch) || (repo.Root is { } root && worktrees.Contains((root, branch))) ? branch : null;

        var started = active.Where(i => i.ProcessId is not null).Select(i => i.ProcessId!).ToHashSet(StringComparer.Ordinal);
        var pieceOf = new Dictionary<string, Draft>(StringComparer.Ordinal);
        List<(PlacedTerminal At, string Branch)> shells = [];
        var away = new Dictionary<string, PlacedTerminal>(StringComparer.Ordinal);
        // By start, so that the answer has the same order each time it is asked for.
        foreach (var at in terminals.OrderBy(t => t.Terminal.StartedAt).ThenBy(t => t.Terminal.ProcessId, StringComparer.Ordinal))
        {
            var id = at.Terminal.ProcessId;
            if (at.Elsewhere)
            {
                away[id] = at;
                continue;
            }
            var branch = Own(at.Repo);
            if (at.Terminal.Agent is null && !started.Contains(id))
            {
                if (branch is not null) shells.Add((at, branch));
                continue;
            }
            var piece = pieceOf[id] = branch is null ? Of("terminal:" + id) : OnBranch(branch);
            piece.Terminals.Add((at, branch is null ? WorkLinkProofs.Itself : WorkLinkProofs.Branch));
        }

        foreach (var item in active)
        {
            var (piece, by) = item.ProcessId is { } pid && pieceOf.TryGetValue(pid, out var its) ? (its, WorkLinkProofs.Terminal)
                : item.Worktree is { } tree ? (OnBranch(tree.Branch), WorkLinkProofs.Branch)
                : (Of("item:" + item.Id), WorkLinkProofs.Itself);
            piece.Items.Add((item, by));
            // It stands in another repository, whose branches say nothing here: the item is what it belongs to.
            if (item.ProcessId is { } starter && away.Remove(starter, out var gone)) piece.Terminals.Add((gone, WorkLinkProofs.Terminal));
        }
        foreach (var item in BacklogOrder.WithinProject(items.Where(i => i.IsWaiting)))
            Of("item:" + item.Id).Items.Add((item, WorkLinkProofs.Itself));
        // Work that ended and a shell say something about a piece that is there, and make none.
        foreach (var item in items.Where(i => !i.IsActive && !i.IsWaiting))
            if (item.Worktree is { } tree && drafts.TryGetValue("branch:" + tree.Branch, out var piece)) piece.Items.Add((item, WorkLinkProofs.Branch));
        foreach (var (at, branch) in shells)
            if (drafts.TryGetValue("branch:" + branch, out var piece)) piece.Terminals.Add((at, WorkLinkProofs.Branch));

        var byHand = new ByHand(drafts, id => id.StartsWith(GoalRules.Branch, StringComparison.Ordinal) ? OnBranch(id[GoalRules.Branch.Length..]) : Of(id),
            corrections ?? [], github.DefaultBranch);
        byHand.Move();
        var (tasksByHand, corrected) = (byHand.Tasks(), byHand.Shown());

        // OrderBy is stable, so the pull requests keep GitHub's order and the backlog its own.
        var titles = tasks.Tasks.GroupBy(t => t.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var seen = (sightings ?? []).ToLookup(s => s.Branch, StringComparer.Ordinal);
        return drafts.Values
            .OrderBy(d => d.Terminals.Count > 0 ? 0 : d.PullRequests.Count > 0 ? 1 : d.Items.Any(i => i.Item.IsActive) ? 2 : 3)
            .Select(d => Piece(d, github, titles, d.Branch is null ? [] : seen[d.Branch], live,
                tasksByHand.GetValueOrDefault(d.Id)) with { Corrections = [.. corrected[d.Id]] }).ToList();
    }

    private static WorkPiece Piece(Draft d, GitHubWork github, Dictionary<string, TrackedTask> open, IEnumerable<WorkSighting> seen,
        IReadOnlyDictionary<string, string?>? live, Dictionary<string, bool>? tasksByHand)
    {
        // An agent that quit leaves its shell behind, and another may have been started in it.
        var here = d.Terminals.Select(t => (t.At.Terminal.ProcessId, t.At.Terminal.Agent)).ToHashSet();
        var earlier = seen.Where(s => !here.Contains((s.ProcessId, s.Agent))).ToList();
        string Now(WorkSighting s) => live is null || !live.TryGetValue(s.ProcessId, out var agent) ? WorkEarlierStates.Ended
            : agent == s.Agent ? WorkEarlierStates.Left : WorkEarlierStates.Quit;
        // Anyone may add an item and name a task in it; only an import, which carries its source's id, proves the link.
        WorkTask Task(string id, string by) => new(id, open.GetValueOrDefault(id)?.Title, open.GetValueOrDefault(id)?.Status, by);
        var proven = d.Items.Where(i => i.Item.Source is { Kind: WorktrackSource.KindName, Ref: not null, SourceId: not null }).Select(i => i.Item.Source!.Ref!)
            .Distinct(StringComparer.Ordinal).ToList();
        var tasks = proven.Where(id => tasksByHand?.GetValueOrDefault(id, true) != false).Select(id => Task(id, WorkLinkProofs.Backlog))
            .Concat((tasksByHand ?? []).Where(t => t.Value && !proven.Contains(t.Key)).Select(t => Task(t.Key, WorkLinkProofs.User))).ToList();
        var (title, from) = d.PullRequests.FirstOrDefault() is { } pr ? (pr.Title, "pull-request")
            : tasks.FirstOrDefault(t => t.Title is not null) is { } task ? (task.Title!, "task")
            : d.Items.FirstOrDefault() is { Item: { } item } ? (item.Title, "backlog")
            : d.Branch is { } branch ? (branch, "branch")
            : (d.Terminals[0].At.Terminal.Name, "terminal");
        // "None is open" cannot be said of a list that was cut short, nor where the user put the open one elsewhere.
        var merged = d.Branch is null || d.PullRequests.Count > 0 || github.PullRequests.Any(p => !p.FromFork && p.Branch == d.Branch) || github.Partial || github.PullRequestsTotal > github.PullRequests.Count ? null
            : github.Merged.Where(m => !m.FromFork && m.Branch == d.Branch).MaxBy(m => m.MergedAt);
        return new WorkPiece(d.Id, title, from, d.Branch,
            merged is null ? null : new WorkMerged(merged.Number, merged.Title, merged.MergedAt, WorkLinkProofs.Branch))
        {
            Folders = d.Terminals.Select(t => t.At.Repo.Root).Concat(d.Items.Where(i => i.Item.IsActive).Select(i => i.Item.WorksIn))
                .OfType<string>().Distinct(StringComparer.Ordinal).ToList(),
            PullRequests = d.PullRequests.Select(p => new WorkPullRequest(p.Number, d.ByUser.Contains(PullRequestPart + p.Number) ? WorkLinkProofs.User : d.Branch is null ? WorkLinkProofs.Itself : WorkLinkProofs.Branch)).ToList(),
            Terminals = d.Terminals.Select(t => new WorkTerminal(t.At.Terminal.ProcessId, t.At.Terminal.Name, t.At.Terminal.Agent,
                t.At.Terminal.State, ProjectSummaryAggregator.Ms(t.At.Terminal.StartedAt), t.By)).ToList(),
            Earlier = earlier.Take(MaxEarlier).Select(s => new WorkEarlierAgent(s.ProcessId, s.Name, s.Agent, Now(s),
                ProjectSummaryAggregator.Ms(s.FirstSeen), ProjectSummaryAggregator.Ms(s.LastSeen), WorkLinkProofs.Seen)).ToList(),
            EarlierTotal = earlier.Count,
            Backlog = d.Items.Select(i => new WorkBacklogItem(i.Item.Id, i.Item.Title, i.Item.State, i.Item.Priority, i.By) { ProcessId = i.Item.IsActive ? i.Item.ProcessId : null }).ToList(),
            Issues = d.PullRequests.SelectMany(p => p.Closes).DistinctBy(i => (i.Number, i.Url))
                .Select(i => new WorkIssue(i.Number, i.Title, i.Url, WorkLinkProofs.PullRequest)).ToList(),
            IssuesMore = d.PullRequests.Any(p => p.ClosesTotal > p.Closes.Count),
            Tasks = tasks,
        };
    }
}
