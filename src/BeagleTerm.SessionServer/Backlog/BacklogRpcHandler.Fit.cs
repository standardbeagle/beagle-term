using System.Globalization;
using BeagleTerm.Acp;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary><c>backlog.fit {project, agent?}</c>: how well this host could take one more agent (<see cref="BacklogFit"/>). Changes nothing.</summary>
internal sealed partial class BacklogRpcHandler
{
    /// <summary>This computer's own use; the daemon shares its meter. Null: not measured.</summary>
    internal Func<CancellationToken, Task<HostResourcesResponse>>? Measure { get; set; }

    /// <summary>Whether an agent's program is found on this host, as a start would look for it.</summary>
    internal Func<string, bool> HasAgent { get; set; } = agent => Path.IsPathRooted(AgentExecutableResolver.Resolve(BacklogAgents.Argv(agent, "").Command));

    private async Task HandleFit(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var agent = request.GetStringParam("agent") ?? BacklogAgents.Claude;
        if (Clean(request.GetStringParam("project"), MaxKeyChars) is not { } project || !BacklogAgents.IsValid(agent))
        {
            await RefuseAsync(client, request, "Name the project, and an agent this host knows", "bad-request", ct);
            return;
        }
        await client.ReplyAsync(request, await FitAsync(project, agent, ct), ct);
    }

    private async Task<BacklogFit> FitAsync(string project, string agent, CancellationToken ct)
    {
        if (_projects.Get(project) is not { } entry || Service.ProjectRoot(entry.Key) is null)
            return new(BacklogFitRefusals.NoProject, false, null, "The project isn't on this host");
        // Off the caller's thread: the first look asks the user's shell for its PATH.
        if (!await Task.Run(() => HasAgent(agent), ct).ConfigureAwait(false))
            return new(BacklogFitRefusals.NoAgent, false, null, $"{agent} isn't installed on this host");
        if (Service.Pause.Blocks(entry.Key))
            return new(BacklogFitRefusals.Paused, false, null, "Paused on this host");

        var (running, most) = (Service.RunningCount, Service.MaxRunning);
        var hasPlace = running < most && Service.NoRoom is null;
        var use = await UseAsync(ct).ConfigureAwait(false);
        var agents = Service.IsLimitSet ? $"{running} of {most} agents running" : $"{running} agent{(running == 1 ? "" : "s")} running";
        return new(null, hasPlace, use?.Load, use is null ? agents : $"{agents}, {use.Value.Text}");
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
