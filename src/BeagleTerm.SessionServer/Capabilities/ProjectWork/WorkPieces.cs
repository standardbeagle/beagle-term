using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities.ProjectView;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>A live terminal and the working tree it stands in.</summary>
internal sealed record PlacedTerminal(LiveTerminal Terminal, RepoIdentity Repo);

/// <summary>
/// Which of a project's pull requests, terminals, backlog items, issues and tasks are one piece of work. Pure, and the
/// one owner of the question. It joins only what a fact proves and never by likeness of names or times:
/// <list type="bullet">
/// <item>a branch other than the shared one joins its open pull requests and the terminals that have it checked out;</item>
/// <item>the terminal the backlog started joins its item, wherever that terminal stands now;</item>
/// <item>a pull request brings the issues it closes, a backlog item the task it was imported from.</item>
/// </list>
/// The default branch joins nothing: several agents on it are several pieces. A plain shell is no work by itself.
/// </summary>
internal static class WorkPieces
{
    internal const int MaxPieces = 200;

    private sealed class Draft(string id, string? branch)
    {
        public string Id { get; } = id;
        public string? Branch { get; } = branch;
        public List<GitHubPullRequest> PullRequests { get; } = [];
        public List<(PlacedTerminal At, string By)> Terminals { get; } = [];
        public List<(BacklogItem Item, string By)> Items { get; } = [];
    }

    /// <param name="github">The last read; its lists may be old or empty.</param>
    /// <param name="terminals">The project's live terminals on this host.</param>
    /// <param name="items">The project's backlog on this host.</param>
    internal static IReadOnlyList<WorkPiece> Build(GitHubWork github, TrackedTasks tasks, IReadOnlyList<PlacedTerminal> terminals,
        IReadOnlyList<BacklogItem> items)
    {
        var drafts = new Dictionary<string, Draft>(StringComparer.Ordinal);
        Draft Of(string id, string? branch = null) =>
            drafts.TryGetValue(id, out var d) ? d : drafts[id] = new Draft(id, branch);
        Draft OnBranch(string branch) => Of("branch:" + branch, branch);

        foreach (var pr in github.PullRequests)
            (pr.FromFork || pr.Branch.Length == 0 || pr.Branch == github.DefaultBranch ? Of($"pr:{pr.Number}") : OnBranch(pr.Branch))
                .PullRequests.Add(pr);

        // Without a default branch from GitHub, the main checkout's branch may be the shared one: it joins nothing unless a
        // pull request is open from it.
        string? Own(RepoIdentity repo) => repo.Detached || repo.Branch is not { Length: > 0 } branch ? null
            : github.DefaultBranch is { } shared ? branch == shared ? null : branch
            : repo.IsLinkedWorktree || drafts.ContainsKey("branch:" + branch) ? branch : null;

        var active = items.Where(i => i.IsActive).ToList();
        var started = active.Where(i => i.ProcessId is not null).Select(i => i.ProcessId!).ToHashSet(StringComparer.Ordinal);
        var pieceOf = new Dictionary<string, Draft>(StringComparer.Ordinal);
        List<(PlacedTerminal At, string Branch)> shells = [];
        foreach (var at in terminals)
        {
            var branch = Own(at.Repo);
            var id = at.Terminal.ProcessId;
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
        }
        foreach (var item in BacklogOrder.WithinProject(items.Where(i => i.State == BacklogStates.Queued)))
            Of("item:" + item.Id).Items.Add((item, WorkLinkProofs.Itself));
        // Work that ended and a shell say something about a piece that is there, and make none.
        foreach (var item in items.Where(i => !i.IsActive && i.State != BacklogStates.Queued))
            if (item.Worktree is { } tree && drafts.TryGetValue("branch:" + tree.Branch, out var piece)) piece.Items.Add((item, WorkLinkProofs.Branch));
        foreach (var (at, branch) in shells)
            if (drafts.TryGetValue("branch:" + branch, out var piece)) piece.Terminals.Add((at, WorkLinkProofs.Branch));

        // OrderBy is stable, so the pull requests keep GitHub's order and the backlog its own.
        var titles = tasks.Tasks.GroupBy(t => t.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        return drafts.Values
            .OrderBy(d => d.Terminals.Count > 0 ? 0 : d.PullRequests.Count > 0 ? 1 : d.Items.Any(i => i.Item.IsActive) ? 2 : 3)
            .Select(d => Piece(d, github, titles)).ToList();
    }

    private static WorkPiece Piece(Draft d, GitHubWork github, Dictionary<string, TrackedTask> open)
    {
        var tasks = d.Items.Where(i => i.Item.Source is { Kind: WorktrackSource.KindName, Ref: not null }).Select(i => i.Item.Source!.Ref!)
            .Distinct(StringComparer.Ordinal).Select(id => new WorkTask(id, open.GetValueOrDefault(id)?.Title, open.GetValueOrDefault(id)?.Status, WorkLinkProofs.Backlog))
            .ToList();
        var (title, from) = d.PullRequests.FirstOrDefault() is { } pr ? (pr.Title, "pull-request")
            : tasks.FirstOrDefault(t => t.Title is not null) is { } task ? (task.Title!, "task")
            : d.Items.FirstOrDefault() is { Item: { } item } ? (item.Title, "backlog")
            : d.Branch is { } branch ? (branch, "branch")
            : (d.Terminals[0].At.Terminal.Name, "terminal");
        var merged = d.Branch is null || d.PullRequests.Count > 0 ? null
            : github.Merged.Where(m => !m.FromFork && m.Branch == d.Branch).MaxBy(m => m.MergedAt);
        return new WorkPiece(d.Id, title, from, d.Branch,
            merged is null ? null : new WorkMerged(merged.Number, merged.Title, merged.MergedAt, WorkLinkProofs.Branch))
        {
            Folders = d.Terminals.Select(t => t.At.Repo.Root).Concat(d.Items.Where(i => i.Item.IsActive).Select(i => i.Item.WorksIn))
                .OfType<string>().Distinct(StringComparer.Ordinal).ToList(),
            PullRequests = d.PullRequests.Select(p => new WorkPullRequest(p.Number, d.Branch is null ? WorkLinkProofs.Itself : WorkLinkProofs.Branch)).ToList(),
            Terminals = d.Terminals.Select(t => new WorkTerminal(t.At.Terminal.ProcessId, t.At.Terminal.Name, t.At.Terminal.Agent,
                t.At.Terminal.State, ProjectSummaryAggregator.Ms(t.At.Terminal.StartedAt), t.By)).ToList(),
            Backlog = d.Items.Select(i => new WorkBacklogItem(i.Item.Id, i.Item.Title, i.Item.State, i.Item.Priority, i.By)).ToList(),
            Issues = d.PullRequests.SelectMany(p => p.Closes).DistinctBy(i => (i.Number, i.Url))
                .Select(i => new WorkIssue(i.Number, i.Title, i.Url, WorkLinkProofs.PullRequest)).ToList(),
            Tasks = tasks,
        };
    }
}
