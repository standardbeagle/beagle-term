using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// <c>project.overview {refresh?}</c>: every project of this host in one answer (<see cref="ProjectOverviews"/>), at once
/// from what was read before. What is old is read after it (<see cref="OverviewReads"/>).
/// </summary>
internal sealed class ProjectOverviewRpcHandler : CapabilityHandler, IAsyncDisposable
{
    private readonly HostWork _host;
    private readonly OverviewReads _reads;

    public override string CapabilityId => CapabilityIds.ProjectOverview;

    public ProjectOverviewRpcHandler(HostWork host)
    {
        _host = host;
        _reads = new OverviewReads(host);
        Register(ProjectOverviewCapabilityMethods.Overview, RpcWork.Plumbing, HandleOverview);
    }

    private async Task HandleOverview(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (request.IsNotification) return;
        try
        {
            var refresh = request.GetParam("refresh") is { ValueKind: System.Text.Json.JsonValueKind.True };
            var moment = await _host.NowAsync(_host.Projects(), ct).ConfigureAwait(false);
            var projects = ProjectOverviews.Of(moment);
            var shown = moment.Projects.ToDictionary(p => p.Entry.Key, StringComparer.Ordinal);
            _reads.Ask(projects.Where(p => !string.IsNullOrEmpty(shown[p.Key].Entry.OriginUrl))
                .Select(p => (shown[p.Key].Entry.OriginUrl!, p.Counts.Running > 0)), refresh);
            await client.WriteResponseAsync(request.Id, new ProjectOverviewResponse(moment.At, SessionServer.InstanceId,
                projects.Count(p => MoreIsComing(shown[p.Key])), moment.Projects.Count,
                NeedsYou.Response(moment, null)) { Projects = projects, GoalsText = moment.Goals.Text }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, ProjectOverviewCapabilityMethods.Overview, ex, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether a later ask knows more of it: it is being read or in line, or a read ended after this answer looked. Counting only
    /// the first would tell a view that nothing more comes while it shows what was before.
    /// </summary>
    private bool MoreIsComing(HostWork.Project shown) => shown.Entry.OriginUrl is { Length: > 0 } origin
        && (_reads.IsReading(origin) || !ReferenceEquals(_host.GitHub.Peek(origin), shown.GitHub) || !ReferenceEquals(_host.Tasks.Peek(origin), shown.Tasks));

    public ValueTask DisposeAsync() => _reads.DisposeAsync();
}
