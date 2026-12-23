using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// <c>project.work {project, refresh?}</c>: a project's pull requests, checks and issues (<see cref="GitHubRepos"/>),
/// and its tasks in worktrack (<see cref="WorktrackTasks"/>).
/// A project is named as <c>project.list</c> names it, or by a folder in it.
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

    public ProjectWorkRpcHandler(IGitHubCli? cli = null, TimeProvider? time = null, IWorktrackCli? worktrack = null)
    {
        _time = time ?? TimeProvider.System;
        _github = new GitHubRepos(cli ?? new GitHubCli(), _time);
        _tasks = new WorktrackTasks(worktrack ?? new WorktrackCli(), _time);
        Register(ProjectWorkCapabilityMethods.Work, RpcWork.Plumbing, HandleWork);
    }

    private async Task HandleWork(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (request.IsNotification) return;
        if (request.GetStringParam("project") is not { Length: > 0 and <= MaxReferenceChars } reference || reference.Contains('\0'))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Name a project or a folder", new { reason = "bad-request" }, ct);
            return;
        }
        try
        {
            var (entry, several) = Find(reference);
            if (entry is null)
            {
                await (several.Count > 0
                    ? client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Several projects have that name",
                        new { reason = "ambiguous", candidates = several.Select(e => new { key = e.Key, name = e.Name }).ToArray() }, ct)
                    : client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "No such project on this host", new { reason = "not-found" }, ct));
                return;
            }
            var refresh = request.GetParam("refresh") is { ValueKind: System.Text.Json.JsonValueKind.True };
            var github = _github.GetAsync(entry.OriginUrl, refresh, ct);
            var tasks = _tasks.GetAsync(entry.OriginUrl, refresh, ct);
            await Task.WhenAll(github, tasks);
            await client.WriteResponseAsync(request.Id, new ProjectWorkResponse(_time.GetUtcNow().ToUnixTimeMilliseconds(),
                SessionServer.InstanceId, entry.Key, entry.Name, await github, await tasks), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, ProjectWorkCapabilityMethods.Work, ex, ct);
        }
    }
}
