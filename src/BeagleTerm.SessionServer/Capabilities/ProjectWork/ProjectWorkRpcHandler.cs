using BeagleTerm.Capabilities;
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

    internal HostWork Host { get; }

    /// <summary>The project a reference names, or the ones it could mean; wired by the daemon.</summary>
    internal Func<string, (ProjectEntry? Entry, IReadOnlyList<ProjectEntry> Ambiguous)> Find { get; init; } = _ => (null, []);

    public ProjectWorkRpcHandler(HostWork host)
    {
        Host = host;
        Register(ProjectWorkCapabilityMethods.Work, RpcWork.Plumbing, HandleWork);
        Register(ProjectWorkCapabilityMethods.Attention, RpcWork.Plumbing, HandleAttention);
    }

    private async Task HandleWork(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (request.IsNotification) return;
        try
        {
            if (await NamedAsync(client, request, Find, ct) is not { } entry) return;
            var refresh = Refresh(request);
            var github = Host.GitHub.GetAsync(entry.OriginUrl, refresh, ct);
            var tasks = Host.Tasks.GetAsync(entry.OriginUrl, refresh, ct);
            await Task.WhenAll(github, tasks);
            // Placed after the reads, which may take seconds: a terminal is where it is when the answer goes out.
            var moment = await Host.NowAsync(entry, await github, await tasks, ct);
            var project = moment.Projects[0];
            await client.WriteResponseAsync(request.Id, new ProjectWorkResponse(moment.At,
                SessionServer.InstanceId, entry.Key, entry.Name, await github, await tasks, project.Pieces.Count)
            {
                Pieces = moment.Pieces(project, WorkPieces.MaxPieces),
                Usual = FinishTimes.Usual(await github),
                GoalsText = moment.Goals.Text,
                TerminalsNotPlaced = moment.NotPlaced,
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
                only = await NamedAsync(client, request, Find, ct);
                if (only is null) return;
                await Host.GitHub.GetAsync(only.OriginUrl, Refresh(request), ct);
            }
            // Asked after the read: the answer is about now.
            var moment = await Host.NowAsync(only is null ? Host.Projects() : [only], ct, pieces: false);
            await client.WriteResponseAsync(request.Id, NeedsYou.Response(moment, only), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, ProjectWorkCapabilityMethods.Attention, ex, ct);
        }
    }

    private static bool Refresh(JsonRpcRequest request) => request.GetParam("refresh") is { ValueKind: System.Text.Json.JsonValueKind.True };

    /// <summary>The project the request names; null when it names none this host knows, and then it has been answered.</summary>
    internal static async Task<ProjectEntry?> NamedAsync(ServerClient client, JsonRpcRequest request,
        Func<string, (ProjectEntry? Entry, IReadOnlyList<ProjectEntry> Ambiguous)> find, CancellationToken ct)
    {
        if (request.GetStringParam("project") is not { Length: > 0 and <= MaxReferenceChars } reference || reference.Contains('\0'))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Name a project or a folder", new { reason = "bad-request" }, ct);
            return null;
        }
        var (entry, several) = find(reference);
        if (entry is null)
            await (several.Count > 0
                ? client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Several projects have that name",
                    new { reason = "ambiguous", candidates = several.Select(e => new { key = e.Key, name = e.Name }).ToArray() }, ct)
                : client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "No such project on this host", new { reason = "not-found" }, ct));
        return entry;
    }
}
