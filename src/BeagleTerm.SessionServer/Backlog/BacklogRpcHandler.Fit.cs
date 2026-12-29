using System.Globalization;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary><c>backlog.fit {project, agent?}</c>: how well this host could take one more agent (<see cref="BacklogFit"/>). Changes nothing.</summary>
internal sealed partial class BacklogRpcHandler
{
    /// <summary>This computer's own use; the daemon shares its meter. Null: not measured.</summary>
    internal Func<CancellationToken, Task<HostResourcesResponse>>? Measure { get; set; }

    /// <summary>Whether an agent's program is found on this host, as a start would look for it.</summary>
    internal Func<string, bool> HasAgent { get => Service.HasAgent; set => Service.HasAgent = value; }

    /// <summary>As many of its own items as may wait for a place while it takes one that no host was chosen for: the rest of those goes to other hosts, or waits for the next look.</summary>
    private const int MostDue = 2;

    /// <summary>A host takes one a round, so more of the same project and agent are of no use, and would keep the others from being asked for.</summary>
    private const int MaxUnassignedAlike = 10;

    private async Task HandleUnassigned(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var alike = new Dictionary<(string Project, string? Agent), int>();
        var items = Service.WithoutHost().Where(i => (alike[(i.Project, i.Agent)] = alike.GetValueOrDefault((i.Project, i.Agent)) + 1) <= MaxUnassignedAlike);
        await client.ReplyAsync(request, new { items = items.Select(i => new { id = i.Id, project = i.Project, agent = i.Agent }).ToArray() }, ct);
    }

    private async Task HandleTakeHere(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await RequireIdAsync(client, request, "id", ct) is not { } id) return;
        // Paused here, it waits here.
        if (Service.Store.Get(id) is { UnassignedHost: true } item && await FitAsync(item.Project, item.Agent, ct) is { Refusal: { } why and not BacklogFitRefusals.Paused } cant)
        {
            await RefuseAsync(client, request, cant.Text, why, ct);
            return;
        }
        var (outcome, taken) = Service.TakeHere(id);
        if (outcome == BacklogService.Outcome.Moving) await RefuseAsync(client, request, BacklogService.HeldText(taken!), "moving", ct);
        else if (outcome != BacklogService.Outcome.Done) await RefuseOutcomeAsync(client, request, outcome, ct, taken);
        else await client.ReplyAsync(request, new { item = Wire(taken!) }, ct);
    }

    private async Task HandleFit(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var agent = NotEmpty(request.GetStringParam("agent"));
        if (Clean(request.GetStringParam("project"), MaxKeyChars) is not { } project || agent is not null && !BacklogAgents.IsValid(agent))
        {
            await RefuseAsync(client, request, "Name the project, and an agent this host knows", "bad-request", ct);
            return;
        }
        await client.ReplyAsync(request, await FitAsync(project, agent, ct), ct);
    }

    private async Task<BacklogFit> FitAsync(string project, string? agent, CancellationToken ct)
    {
        if (_projects.Get(project) is not { } entry || Service.ProjectRoot(entry.Key) is null)
            return new(BacklogFitRefusals.NoProject, false, null, "The project isn't on this host");
        // Off the caller's thread: the first look asks the user's shell for its PATH.
        if (!await Task.Run(() => agent is null ? BacklogAgents.All.Any(HasAgent) : HasAgent(agent), ct).ConfigureAwait(false))
            return new(BacklogFitRefusals.NoAgent, false, null, agent is null ? BacklogService.NoAgentText : $"{agent} isn't installed on this host");
        if (Service.Pause.Blocks(entry.Key))
            return new(BacklogFitRefusals.Paused, false, null, "Paused on this host", TakesFiles: TakesFiles);

        var (running, most) = (Service.RunningCount, Service.MaxRunning);
        var hasPlace = running < most && Service.NoRoom is null;
        var isFree = hasPlace && Service.DueCount < Math.Min(most - running, MostDue);
        var use = await UseAsync(ct).ConfigureAwait(false);
        var agents = Service.IsLimitSet ? $"{running} of {most} agents running" : $"{running} agent{(running == 1 ? "" : "s")} running";
        return new(null, hasPlace, use?.Load, use is null ? agents : $"{agents}, {use.Value.Text}", isFree, TakesFiles);
    }

    private async Task<(double Load, string Text)?> UseAsync(CancellationToken ct)
    {
        if (Measure is not { } measure) return null;
        HostResourcesResponse r;
        try { r = await measure(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"backlog: this host's use could not be measured ({ex.GetType().Name})");
            return null;
        }
        double? cpu = r is { CpuCores: { } used, LogicalCores: > 0 } ? Math.Clamp(used / r.LogicalCores, 0, 1) : null;
        double? memory = r is { MemUsedMb: { } inUse, MemTotalMb: > 0 and var total } ? Math.Clamp((double)inUse / total, 0, 1) : null;
        if (cpu is null && memory is null) return null;
        var said = new[] { cpu is { } c ? $"processor {Percent(c)} busy" : null, memory is { } m ? $"memory {Percent(m)} full" : null };
        return (Math.Max(cpu ?? 0, memory ?? 0), string.Join(", ", said.OfType<string>()));
    }

    private static string Percent(double share) => Math.Round(share * 100).ToString(CultureInfo.InvariantCulture) + "%";
}
