using System.Text.Json;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>What <c>project.overview</c> says of each project, from one <see cref="HostWork.Moment"/>: the counts, the order and what is shown. Pure.</summary>
internal static class ProjectOverviews
{
    internal const int MaxProjects = 200;
    internal const int MaxPieces = 12;
    /// <summary>
    /// How much all pieces of one answer may take, as JSON: a view asks again and again. Past it the later projects show
    /// fewer pieces than they have, which their totals say.
    /// </summary>
    internal const int MaxPiecesBytes = 1024 * 1024;

    /// <summary>Those with something under way or waiting for the user first, then by name.</summary>
    public static IReadOnlyList<ProjectOverview> Of(HostWork.Moment moment, int maxPiecesBytes = MaxPiecesBytes)
    {
        var agents = moment.ForAgents.CountBy(i => i.Key ?? "").ToDictionary(StringComparer.Ordinal);
        var left = maxPiecesBytes;
        return moment.Projects.Select(p => Of(p, moment.Pieces(p), moment.NeedsYouIn(p).Count, agents.GetValueOrDefault(p.Entry.Key)))
            .OrderBy(p => p.Counts.NeedsYou > 0 || p.Counts.Running > 0 ? 0 : 1)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Key, StringComparer.Ordinal)
            .Take(MaxProjects)
            .Select(p => p with { Pieces = [.. p.Pieces.TakeWhile(piece => (left -= JsonSerializer.SerializeToUtf8Bytes(piece).Length) >= 0)] })
            .ToList();
    }

    private static ProjectOverview Of(HostWork.Project project, IReadOnlyList<WorkPiece> pieces, int needsYou, int forAgents)
    {
        var (github, tasks) = (project.GitHub, project.Tasks);
        // A source that was never read has no numbers, and a list that was cut short does not say how many drafts there are.
        var read = github?.ReadAt is not null;
        int? late = pieces.Any(p => p.Late is { State: not WorkLateStates.NoBasis }) ? pieces.Count(p => p.Late?.State == WorkLateStates.Late) : null;
        var counts = new OverviewCounts(needsYou, forAgents, pieces.Count(p => WorkStages.IsUnderWay(p.Stage!.State)),
            pieces.Count(p => p.Stage!.State == WorkStageStates.Queued), pieces.Count(p => p.Stage!.Unattended),
            read ? github!.PullRequestsTotal : null,
            read && github!.PullRequestsTotal <= github.PullRequests.Count ? github.PullRequests.Count(p => p.Draft) : null,
            read ? github!.IssuesTotal : null, tasks?.ReadAt is not null ? tasks.Total : null,
            late) { AtLeast = AtLeastOf(project, late, pieces.Any(p => p.Late is { State: WorkLateStates.NoBasis } or { State: WorkLateStates.InTime, OfThoseRead: true })) };
        var prs = (github?.PullRequests ?? []).ToDictionary(p => p.Number);
        return new ProjectOverview(project.Entry.Key, project.Entry.Name, github?.Url ?? PageOf(project.Entry.OriginUrl),
            new OverviewSource(github?.State, github?.Text, github?.ReadAt, github?.ResumesAt), new OverviewSource(tasks?.State, tasks?.Text, tasks?.ReadAt),
            counts, pieces.Count, NextOf(pieces, prs))
        {
            // OrderBy is stable: what is not dated against each other keeps the order the pieces have.
            Pieces = [.. pieces.OrderBy(p => RankOf(p.Stage!.State)).ThenByDescending(p => RankOf(p.Stage!.State) == 3 ? WorkStages.ChangedAt(p, prs) : 0).Take(MaxPieces)],
        };
    }

    private static int RankOf(string state) => state == WorkStageStates.WaitsForUser ? 0 : WorkStages.IsUnderWay(state) ? 1 : state == WorkStageStates.Queued ? 2 : 3;

    /// <summary>The counts that are the least there is; null when there are none.</summary>
    private static IReadOnlyList<string>? AtLeastOf(HostWork.Project project, int? late, bool someNotJudged)
    {
        var names = new List<string>();
        if (project.PullRequestsCut) names.AddRange(["forAgents", "running", "unattended", "piecesTotal"]);
        if ((project.PullRequestsCut || someNotJudged) && late is not null) names.Add("late");
        if (project.GitHub is { Partial: true, ReadAt: not null }) names.AddRange(["pullRequests", "issues"]);
        if (project.Tasks is { More: true, ReadAt: not null }) names.Add("tasks");
        return names.Count == 0 ? null : names;
    }

    /// <summary>
    /// The first in the merge queue, with or without a measured estimate: the queue is what says so. Else, of the pieces with
    /// an estimate that nothing holds up, the one half of the comparable ones had merged by soonest.
    /// </summary>
    private static OverviewNext? NextOf(IReadOnlyList<WorkPiece> pieces, IReadOnlyDictionary<int, GitHubPullRequest> prs)
    {
        int Place(WorkPiece p) => p.PullRequests.Select(x => prs.GetValueOrDefault(x.Number)?.MergeQueue?.Position ?? int.MaxValue).DefaultIfEmpty(int.MaxValue).Min();
        var next = pieces.Where(p => p.Stage!.State == WorkStageStates.InMergeQueue).MinBy(Place) ?? pieces
            .Where(p => p.Finish is { State: WorkFinishStates.Estimated, HalfBy: not null }
                && p.Stage is { State: WorkStageStates.Working or WorkStageStates.ChecksRunning or WorkStageStates.Passed, Unattended: false })
            .MinBy(p => p.Finish!.HalfBy);
        return next is null ? null : new OverviewNext(next.Id, next.Title, next.Finish ?? new WorkFinish(WorkFinishStates.NoBasis, null));
    }

    /// <summary>Known without a read where the address is GitHub's own; another host may be no GitHub server.</summary>
    private static string? PageOf(string? origin) => GitHubRepos.Parse(origin) is { IsGitHubCom: true } name ? $"https://{name.Host}/{name.Full}" : null;
}
