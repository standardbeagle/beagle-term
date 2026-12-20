using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// <c>fleet.startNow</c> and <c>fleet.prio</c>: tman 0.24's queue controls, performed by the aggregator on the machine that
/// runs the work (locally or over ssh, as <c>fleet.cancel</c>'s <c>tman kill</c>). Who may do what is
/// <see cref="FleetQueueControl.Refusal"/>; the window always acts as the user (<c>force: "user"</c> after its confirm).
/// <list type="bullet">
/// <item><c>fleet.startNow {machine, allocationId, reason?}</c> → <c>{changed, waitingOn?}</c>: <c>tman start-now</c>.
/// tman starts it at the next admission pass if the room the machine really has fits it; the pressure guard and the
/// memory floor still stand, and the snapshot's <c>waitingOn</c> then says what it waits on.</item>
/// <item><c>fleet.prio {machine, allocationId, priority}</c> → <c>{changed}</c>: <c>tman prio</c> on one waiting run.</item>
/// <item><c>fleet.prio {repo, priority}</c> → <c>{changed, future}</c>: every waiting run of the project on every machine
/// (<c>tman prio --label repo=</c>), and — when the inventory names a hub with fleet-run — its runs from now on
/// (<c>fleet-run prio --project</c>; <c>future: true</c>). Without one, <c>future</c> is false: only today's waiters moved.</item>
/// </list>
/// </summary>
internal sealed partial class FleetRpcHandler
{
    /// <summary>Runs a fleet tool other than tman (fleet-run) on a machine; tests replace it.</summary>
    internal Func<ITmanTransport, string, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<TmanResult>> RunProgram { get; set; } =
        TmanExec.RunProgramAsync;

    private async Task StartNowAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var (target, poller, mine, byWindow, force) = await ResolveRunAsync(client, request, ct).ConfigureAwait(false);
        if (target is null || poller is null) return;
        if (FleetQueueControl.Refusal(byWindow, force, mine, project: false, priority: null) is { } refusal)
        { await FailAsync(client, request, refusal, ct); return; }
        if (target.State != "waiting") { await FailAsync(client, request, "not-waiting", ct); return; }
        if (FleetQueueControl.CleanReason(request.GetStringParam("reason"), byWindow) is not { } reason)
        { await FailAsync(client, request, "bad-request", ct); return; }

        var result = await poller.Run(poller.Transport, FleetQueueControl.StartNowArgs(target.Id, reason), FleetMachinePoller.CallTimeout, ct)
            .ConfigureAwait(false);
        if (FleetQueueControl.FailureOf(result, poller.Transport.ViaSsh) is { } failure) { await FailAsync(client, request, failure, ct); return; }
        poller.Wake();
        Allocations?.MarkDirty();
        await client.ReplyAsync(request, new
        {
            changed = FleetQueueControl.ParseChanged(result.Stdout, target.Machine),
            // What it waited on as of the last poll; the next snapshot says whether the guard still holds it.
            waitingOn = target.WaitingOn,
        }, ct);
    }

    private async Task PrioAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (GetIntParam(request, "priority") is not int priority || !FleetQueueControl.ValidPriority(priority))
        { await FailAsync(client, request, "bad-request", ct); return; }

        var repo = request.GetStringParam("repo");
        if (repo is not null)
        {
            await ProjectPrioAsync(client, request, repo, priority, ct).ConfigureAwait(false);
            return;
        }

        var (target, poller, mine, byWindow, force) = await ResolveRunAsync(client, request, ct).ConfigureAwait(false);
        if (target is null || poller is null) return;
        if (FleetQueueControl.Refusal(byWindow, force, mine, project: false, priority) is { } refusal)
        { await FailAsync(client, request, refusal, ct); return; }
        if (target.State != "waiting") { await FailAsync(client, request, "not-waiting", ct); return; }

        var result = await poller.Run(poller.Transport, FleetQueueControl.PrioArgs(target.Id, priority), FleetMachinePoller.CallTimeout, ct)
            .ConfigureAwait(false);
        if (FleetQueueControl.FailureOf(result, poller.Transport.ViaSsh) is { } failure) { await FailAsync(client, request, failure, ct); return; }
        poller.Wake();
        Allocations?.MarkDirty();
        await client.ReplyAsync(request, new { changed = FleetQueueControl.ParseChanged(result.Stdout, target.Machine) }, ct);
    }

    private async Task ProjectPrioAsync(ServerClient client, JsonRpcRequest request, string repo, int priority, CancellationToken ct)
    {
        var alloc = Allocations!;
        var (holder, byWindow, refusal0) = Asker(client, request);
        if (holder is null && !byWindow) { await FailAsync(client, request, refusal0!, ct); return; }
        if (!FleetQueueControl.ValidRepo(repo)) { await FailAsync(client, request, "bad-request", ct); return; }
        var force = request.GetStringParam("force") == "user" && byWindow;
        if (FleetQueueControl.Refusal(byWindow, force, mine: false, project: true, priority) is { } refusal)
        { await FailAsync(client, request, refusal, ct); return; }

        // Today's waiters, on every machine that answers (a machine with nothing of the project waiting says exit 3: fine).
        var args = FleetQueueControl.ProjectPrioArgs(repo, priority);
        // Only machines that answered their last poll: an unreachable or stale one (a tablet asleep) would only time out.
        var pollers = alloc.Pollers.Where(p => p.Last.State == "ok").ToList();
        var results = await Task.WhenAll(pollers.Select(async p =>
            (Poller: p, Result: await p.Run(p.Transport, args, FleetMachinePoller.CallTimeout, ct).ConfigureAwait(false)))).ConfigureAwait(false);
        var changed = new List<FleetQueueChange>();
        foreach (var (p, r) in results)
        {
            if (FleetQueueControl.FailureOf(r, p.Transport.ViaSsh) is not null) continue;
            changed.AddRange(FleetQueueControl.ParseChanged(r.Stdout, p.Machine));
            p.Wake();
        }

        // Its runs from now on: fleet-run on the hub keeps the project's priority (label prio=n on what it starts).
        var future = false;
        if (alloc.Machines.FirstOrDefault(m => m.Role == "hub") is { } hub && alloc.Poller(hub.Name) is { } hubPoller)
        {
            var r = await RunProgram(hubPoller.Transport, "fleet-run", FleetQueueControl.FleetRunProjectPrioArgs(repo, priority),
                FleetMachinePoller.CallTimeout, ct).ConfigureAwait(false);
            if (FleetQueueControl.FailureOf(r, hubPoller.Transport.ViaSsh) is null)
            {
                future = true;
                foreach (var c in FleetQueueControl.ParseChanged(r.Stdout, hub.Name))
                    if (!changed.Any(x => x.Id == c.Id)) changed.Add(c);
            }
        }
        if (changed.Count == 0 && !future) { await FailAsync(client, request, "not-found", ct); return; }
        alloc.MarkDirty();
        await client.ReplyAsync(request, new { changed, future }, ct);
    }

    /// <summary>
    /// The waiting tman run a per-run control names, from the snapshot (<c>machine</c> + <c>allocationId</c>), and whether it is
    /// the asker's own — the same proof as a cancel: the terminal that started it (its wrap or fleet-run's <c>btproc</c>
    /// label) or its agent session. Replies the refusal itself and returns no target when there is none.
    /// </summary>
    private async Task<(FleetAllocationWire? Target, FleetMachinePoller? Poller, bool Mine, bool ByWindow, bool Force)> ResolveRunAsync(
        ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var alloc = Allocations!;
        var (holder, byWindow, refusal) = Asker(client, request);
        if (holder is null && !byWindow) { await FailAsync(client, request, refusal!, ct); return default; }
        var force = request.GetStringParam("force") == "user" && byWindow;
        var id = request.GetStringParam("allocationId");
        var machine = request.GetStringParam("machine");
        if (string.IsNullOrEmpty(id) || id.Length > MaxIdChars || !TmanExec.IsPlainWord(id)) { await FailAsync(client, request, "bad-request", ct); return default; }
        var snapshot = alloc.Snapshot();
        var candidates = snapshot.Allocations.Where(a => a.Source == "tman" && a.Id == id
            && (string.IsNullOrEmpty(machine) || string.Equals(a.Machine, machine, StringComparison.OrdinalIgnoreCase))).ToList();
        if (candidates.Count == 0) { await FailAsync(client, request, "not-found", ct); return default; }
        if (candidates.Count > 1) { await FailAsync(client, request, "bad-request", ct); return default; }
        var target = candidates[0];
        var poller = alloc.Poller(target.Machine);
        if (poller is null) { await FailAsync(client, request, "unknown", ct); return default; }
        // Shown from its last answer (stale) is not reachable now: its waiters may have moved, and the command would time out.
        if (poller.Last.State != "ok") { await FailAsync(client, request, "unreachable", ct); return default; }
        return (target, poller, IsCallersRun(alloc, target, holder), byWindow, force);
    }

    /// <summary>Whether a tman run is the asker's own: the proof <c>fleet.cancel</c> uses.</summary>
    private static bool IsCallersRun(FleetAllocations alloc, FleetAllocationWire target, FleetHolder? holder) =>
        holder is not null && (
            target.Owner?.ProcessId is { } op && target.Owner.Host == alloc.LocalMachine && holder.Host == FleetHolder.LocalHost && op == holder.ProcessId
            || target.AgentSession is { } s && holder.Host == FleetHolder.LocalHost && alloc.SessionOf(holder.ProcessId) == s
            || target.Labels.TryGetValue("btproc", out var bp) && holder.Host == FleetHolder.LocalHost && bp == holder.ProcessId);

}
