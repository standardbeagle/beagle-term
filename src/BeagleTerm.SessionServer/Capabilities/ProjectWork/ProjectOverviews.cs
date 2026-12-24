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
        var user = moment.NeedsYou.CountBy(i => i.Key ?? "").ToDictionary(StringComparer.Ordinal);
        var agents = moment.ForAgents.CountBy(i => i.Key ?? "").ToDictionary(StringComparer.Ordinal);
        var left = maxPiecesBytes;
        return moment.Projects.Select(p => Of(p, moment.Pieces(p), user.GetValueOrDefault(p.Entry.Key), agents.GetValueOrDefault(p.Entry.Key)))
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
        var counts = new OverviewCounts(needsYou, forAgents, pieces.Count(p => WorkStages.IsUnderWay(p.Stage!.State)),
            pieces.Count(p => p.Stage!.State == WorkStageStates.Queued), pieces.Count(p => p.Stage!.Unattended),
            read ? github!.PullRequestsTotal : null,
            read && github!.PullRequestsTotal <= github.PullRequests.Count ? github.PullRequests.Count(p => p.Draft) : null,
            read ? github!.IssuesTotal : null, tasks?.ReadAt is not null ? tasks.Total : null,
            pieces.Any(p => p.Late is { State: not WorkLateStates.NoBasis }) ? pieces.Count(p => p.Late?.State == WorkLateStates.Late) : null);
        var prs = (github?.PullRequests ?? []).ToDictionary(p => p.Number);
        return new ProjectOverview(project.Entry.Key, project.Entry.Name, github?.Url ?? PageOf(project.Entry.OriginUrl),
            new OverviewSource(github?.State, github?.Text, github?.ReadAt), new OverviewSource(tasks?.State, tasks?.Text, tasks?.ReadAt),
            counts, pieces.Count, NextOf(pieces))
        {
            // OrderBy is stable: what is not dated against each other keeps the order the pieces have.
            Pieces = [.. pieces.OrderBy(p => RankOf(p.Stage!.State)).ThenByDescending(p => RankOf(p.Stage!.State) == 3 ? WorkStages.ChangedAt(p, prs) : 0).Take(MaxPieces)],
        };
    }

    private static int RankOf(string state) => state == WorkStageStates.WaitsForUser ? 0 : WorkStages.IsUnderWay(state) ? 1 : state == WorkStageStates.Queued ? 2 : 3;

    /// <summary>
    /// Of the pieces with a measured estimate that nothing holds up, the one in the merge queue, else the one half of the
    /// comparable ones had merged by soonest.
    /// </summary>
    private static OverviewNext? NextOf(IReadOnlyList<WorkPiece> pieces) => pieces
        .Where(p => p.Finish is { State: WorkFinishStates.Estimated, HalfBy: not null }
            && p.Stage is { State: WorkStageStates.InMergeQueue or WorkStageStates.Working or WorkStageStates.ChecksRunning or WorkStageStates.Passed, Unattended: false })
        .OrderBy(p => p.Stage!.State == WorkStageStates.InMergeQueue ? 0 : 1).ThenBy(p => p.Finish!.HalfBy)
        .Select(p => new OverviewNext(p.Id, p.Title, p.Finish!)).FirstOrDefault();

    /// <summary>Known without a read where the address is GitHub's own; another host may be no GitHub server.</summary>
    private static string? PageOf(string? origin) => GitHubRepos.Parse(origin) is { IsGitHubCom: true } name ? $"https://{name.Host}/{name.Full}" : null;
}
