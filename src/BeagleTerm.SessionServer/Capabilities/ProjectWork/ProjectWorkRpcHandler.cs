using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// <c>project.work {project, refresh?}</c>: a project's pull requests, checks and issues (<see cref="GitHubRepos"/>),
/// its tasks in worktrack (<see cref="WorktrackTasks"/>), and which of them, this host's terminals and its backlog are one
/// piece of work (<see cref="WorkPieces"/>).
/// A project is named as <c>project.list</c> names it, or by a folder in it.
/// <c>project.attention {project?, refresh?}</c>: what waits for the user and what for an agent (<see cref="NeedsYou"/>).
/// </summary>
internal sealed class ProjectWorkRpcHandler : CapabilityHandler
{
    internal const int MaxReferenceChars = 4200;

    public override string CapabilityId => CapabilityIds.ProjectWork;

    private readonly GitHubRepos _github;
    private readonly WorktrackTasks _tasks;
    private readonly TimeProvider _time;

    /// <summary>The project a reference names, or the ones it could mean; wired by the daemon.</summary>
    internal Func<string, (ProjectEntry? Entry, IReadOnlyList<ProjectEntry> Ambiguous)> Find { get; set; } = _ => (null, []);
    /// <summary>A project's live terminals on this host, by its key, and the named ones wherever they stand; wired by the daemon.</summary>
    internal Func<string, IReadOnlySet<string>, CancellationToken, Task<IReadOnlyList<PlacedTerminal>>> Terminals { get; set; } = (_, _, _) => Task.FromResult<IReadOnlyList<PlacedTerminal>>([]);
    /// <summary>All terminals that run on this host, with the agent in each now; wired by the daemon.</summary>
    internal Func<IReadOnlyDictionary<string, string?>> Live { get; set; } = () => new Dictionary<string, string?>();
    /// <summary>Who was seen on which branch; the daemon opens the kept one.</summary>
    internal WorkSightings Sightings { get; set; } = new(null);
    /// <summary>The backlog items on this host; wired by the daemon.</summary>
    internal Func<IReadOnlyList<BacklogItem>> Items { get; set; } = () => [];

    /// <summary>The projects this host knows; wired by the daemon.</summary>
    internal Func<IReadOnlyList<ProjectEntry>> Projects { get; set; } = () => [];
    /// <summary>Every live terminal of this host and where it stands; wired by the daemon.</summary>
    internal Func<CancellationToken, Task<IReadOnlyList<(LiveTerminal Terminal, ProjectRef? Project, RepoIdentity Repo)>>> Everywhere { get; set; } =
        _ => Task.FromResult<IReadOnlyList<(LiveTerminal, ProjectRef?, RepoIdentity)>>([]);
    /// <summary>What asks for somebody now, given where every terminal stands; wired by the daemon.</summary>
    internal Func<IReadOnlyList<(LiveTerminal Terminal, ProjectRef? Project, RepoIdentity Repo)>, NeedsYou.Facts> Asking { get; set; } = _ => new([], [], []);

    public ProjectWorkRpcHandler(IGitHubCli? cli = null, TimeProvider? time = null, IWorktrackCli? worktrack = null)
    {
        _time = time ?? TimeProvider.System;
        _github = new GitHubRepos(cli ?? new GitHubCli(), _time);
        _tasks = new WorktrackTasks(worktrack ?? new WorktrackCli(), _time);
        Register(ProjectWorkCapabilityMethods.Work, RpcWork.Plumbing, HandleWork);
        Register(ProjectWorkCapabilityMethods.Attention, RpcWork.Plumbing, HandleAttention);
    }

    private async Task HandleWork(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (request.IsNotification) return;
        try
        {
            if (await NamedAsync(client, request, ct) is not { } entry) return;
            var refresh = Refresh(request);
            var github = _github.GetAsync(entry.OriginUrl, refresh, ct);
            var tasks = _tasks.GetAsync(entry.OriginUrl, refresh, ct);
            await Task.WhenAll(github, tasks);
            // Placed after the reads, which may take seconds: a terminal is where it is when the answer goes out.
            var items = Items().Where(i => i.Project == entry.Key).ToList();
            var started = items.Where(i => i.IsActive).Select(i => i.ProcessId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var placed = await Terminals(entry.Key, started, ct);
            foreach (var at in placed.Where(t => !t.Elsewhere)) Sightings.Record(at.Terminal, entry.Key, at.Repo.Branch);
            var pieces = WorkPieces.Build(await github, await tasks, placed, items, Sightings.Of(entry.Key), Live());
            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            await client.WriteResponseAsync(request.Id, new ProjectWorkResponse(now,
                SessionServer.InstanceId, entry.Key, entry.Name, await github, await tasks, pieces.Count)
            {
                Pieces = FinishTimes.With(pieces.Take(WorkPieces.MaxPieces).ToList(), await github, now),
                Usual = FinishTimes.Usual(await github),
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, ProjectWorkCapabilityMethods.Work, ex, ct);
        }
    }

    private async Task HandleAttention(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (request.IsNotification) return;
        try
        {
            ProjectEntry? only = null;
            if (request.GetParam("project") is { ValueKind: not System.Text.Json.JsonValueKind.Null and not System.Text.Json.JsonValueKind.Undefined })
            {
                only = await NamedAsync(client, request, ct);
                if (only is null) return;
                await _github.GetAsync(only.OriginUrl, Refresh(request), ct);
            }
            // The terminals after the read, and what they ask after that: the answer is about now.
            var everywhere = await Everywhere(ct);
            var items = Items();
            var live = Live();
            var works = new List<NeedsYou.Work>();
            var notRead = 0;
            foreach (var project in only is null ? Projects() : [only])
            {
                if (GitHubRepos.Parse(project.OriginUrl) is null) continue;
                var github = _github.Peek(project.OriginUrl);
                // What an earlier read found is still listed, with its age; it does not make up for a read that failed since.
                if (github?.State is not (GitHubWorkStates.Ok or GitHubWorkStates.NotGitHub)) notRead++;
                if (github?.ReadAt is null) continue;
                var mine = items.Where(i => i.Project == project.Key).ToList();
                var started = mine.Where(i => i.IsActive).Select(i => i.ProcessId).OfType<string>().ToHashSet(StringComparer.Ordinal);
                var placed = everywhere.Where(t => t.Project?.Key == project.Key || started.Contains(t.Terminal.ProcessId))
                    .Select(t => new PlacedTerminal(t.Terminal, t.Repo, Elsewhere: t.Project?.Key != project.Key)).ToList();
                works.Add(new(project.Key, project.Name, github, WorkPieces.Build(github, NoTasks, placed, mine, Sightings.Of(project.Key), live)));
            }
            // Decided over the whole host, so a wait is one wait whichever project asks; then only the asked one's.
            var (user, agents) = NeedsYou.Decide(Asking(everywhere), works);
            if (only is not null)
                (user, agents) = ([.. user.Where(i => i.Key == only.Key)], [.. agents.Where(i => i.Key == only.Key)]);
            await client.WriteResponseAsync(request.Id, new ProjectAttentionResponse(_time.GetUtcNow().ToUnixTimeMilliseconds(),
                SessionServer.InstanceId, only?.Key, only?.Name, user.Count, agents.Count, notRead)
            {
                NeedsYou = [.. user.Take(NeedsYou.MaxItems)],
                ForAgents = [.. agents.Take(NeedsYou.MaxItems)],
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, ProjectWorkCapabilityMethods.Attention, ex, ct);
        }
    }

    /// <summary>Who owns a pull request does not depend on tasks, so they are not read for it.</summary>
    private static readonly TrackedTasks NoTasks = new("ok");

    private static bool Refresh(JsonRpcRequest request) => request.GetParam("refresh") is { ValueKind: System.Text.Json.JsonValueKind.True };

    /// <summary>The project the request names; null when it names none this host knows, and then it has been answered.</summary>
    private async Task<ProjectEntry?> NamedAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.GetStringParam("project") is not { Length: > 0 and <= MaxReferenceChars } reference || reference.Contains('\0'))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Name a project or a folder", new { reason = "bad-request" }, ct);
            return null;
        }
        var (entry, several) = Find(reference);
        if (entry is null)
            await (several.Count > 0
                ? client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Several projects have that name",
                    new { reason = "ambiguous", candidates = several.Select(e => new { key = e.Key, name = e.Name }).ToArray() }, ct)
                : client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "No such project on this host", new { reason = "not-found" }, ct));
        return entry;
    }
}
