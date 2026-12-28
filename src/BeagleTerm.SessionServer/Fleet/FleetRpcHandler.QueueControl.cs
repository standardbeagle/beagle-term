using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// <c>fleet.startNow</c> and <c>fleet.prio</c>: tman 0.24's queue controls, performed by the aggregator on the machine that
/// runs the work (locally or over ssh, as <c>fleet.cancel</c>'s <c>tman kill</c>). Who may do what is
/// <see cref="FleetQueueControl.Refusal"/> (a start-now, the user's alone: <see cref="FleetQueueControl.StartRefusal"/>, a priority: <see cref="FleetQueueControl.PrioRefusal"/>, a project's: <see cref="FleetQueueControl.ProjectRefusal"/>); the window always acts as the user (<c>force: "user"</c> after its confirm).
/// <list type="bullet">
/// <item><c>fleet.startNow {machine, allocationId, reason?}</c> → <c>{changed, waitingOn?}</c>: <c>tman start-now</c>.
/// tman starts it at the next admission pass if the room the machine really has fits it; the pressure guard and the
/// memory floor still stand, and the snapshot's <c>waitingOn</c> then says what it waits on.</item>
/// <item><c>fleet.prio {machine, allocationId, priority}</c> → <c>{changed}</c>: <c>tman prio</c> on one waiting run (an agent: lowers its own only).</item>
/// <item><c>fleet.prio {repo, priority}</c> → <c>{changed, future}</c> (an agent: lowers its own project only): every waiting run of the project on every machine
/// (<c>tman prio --label repo=</c>), and — when the inventory names a hub with fleet-run — its runs from now on
/// (<c>fleet-run prio --project</c>; <c>future: true</c>). Without one, <c>future</c> is false: only today's waiters moved.</item>
/// </list>
/// </summary>
internal sealed partial class FleetRpcHandler
{
    /// <summary>Runs a fleet tool other than tman (fleet-run) on a machine; tests replace it.</summary>
    internal Func<ITmanTransport, string, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<TmanResult>> RunProgram { get; set; } =
        TmanExec.RunProgramAsync;

    /// <summary>Reads fleet-run's project priorities on the hub (<see cref="FleetQueueControl.PrioritiesScript"/>); tests replace it.</summary>
    internal Func<ITmanTransport, CancellationToken, Task<string?>> ReadPriorities { get; set; } = async (t, ct) =>
        t.ShellFor(["-s"]) is { } sh
            ? await Provenance.ProcChain.RunShAsync(sh.File, sh.Args, FleetQueueControl.PrioritiesScript, FleetMachinePoller.CallTimeout, ct)
                .ConfigureAwait(false)
            : null;

    /// <summary>The repository name of the project this daemon files a live terminal under. Set by the server.</summary>
    internal Func<string, string?>? ProjectOf { get; set; }

    /// <summary>The program that runs in a live terminal of this daemon: its name only, never its arguments. Set by the server.</summary>
    internal Func<string, string?>? ProgramOf { get; set; }

    /// <summary>The forwarded field naming the caller's project as ITS daemon files it: written by that daemon, believed from the window only.</summary>
    internal const string CallerProjectParam = "callerProject";

    // One project change at a time: an agent's is "read what it is now, then lower it", and two at once could undo each other.
    private readonly SemaphoreSlim _projectPrio = new(1, 1);

    /// <summary>The window's signed proof for one start-now. Never in <see cref="ForwardFields"/>, an argument or a log.</summary>
    internal const string GrantParam = "grant";

    /// <summary>Said by a window that can sign one, so an older window is never asked for what it does not know.</summary>
    internal const string SignsGrantsParam = "signsGrants";

    internal const string GrantNotAccepted =
        "The machine did not accept this window's signature: its copy of the window's key is out of date, or one of the two clocks is wrong.";

    private async Task StartNowAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var (target, poller, mine, byWindow, force) = await ResolveRunAsync(client, request, ct).ConfigureAwait(false);
        if (target is null || poller is null) return;
        if (FleetQueueControl.StartRefusal(byWindow, force, mine) is { } refusal)
        { await FailAsync(client, request, refusal, ct); return; }
        if (target.State != "waiting") { await FailAsync(client, request, "not-waiting", ct); return; }
        if (FleetQueueControl.CleanReason(request.GetStringParam("reason")) is not { } reason)
        { await FailAsync(client, request, "bad-request", ct); return; }

        // A machine that holds a window's key lets nobody else start a run past a protected waiter, and "window: true" is only a
        // claim. A window that can sign is asked to, for this run on this machine; one that cannot asks unsigned.
        var grant = request.GetStringParam(GrantParam);
        if (grant is not null && !FleetQueueControl.ValidGrant(grant)) { await FailAsync(client, request, "bad-request", ct); return; }
        if (grant is null && request.GetParam(SignsGrantsParam) is { ValueKind: JsonValueKind.True }
            && poller.Last.Queue is { TakesWindowGrants: true, HostName: { Length: > 0 } host })
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, Reasons["grant-needed"],
                new { reason = "grant-needed", host, run = target.Id }, ct).ConfigureAwait(false);
            return;
        }

        var result = grant is null
            ? await poller.Run(poller.Transport, FleetQueueControl.StartNowArgs(target.Id, reason), FleetMachinePoller.CallTimeout, ct).ConfigureAwait(false)
            : await poller.RunWithInput(poller.Transport, FleetQueueControl.GrantedStartNowArgs(target.Id, reason), grant + "\n",
                FleetMachinePoller.CallTimeout, ct).ConfigureAwait(false);
        if (FleetQueueControl.FailureOf(result, poller.Transport.ViaSsh) == "would-delay")
        {
            var text = FleetQueueControl.DelayText(result.Stdout) ?? Reasons["would-delay"];
            // tman refuses no request whose grant it accepted
            if (grant is not null) text = text.TrimEnd('.') + ". " + GrantNotAccepted;
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, text, new { reason = "would-delay" }, ct).ConfigureAwait(false);
            return;
        }
        if (FleetQueueControl.FailureOf(result, poller.Transport.ViaSsh) is { } failure) { await FailAsync(client, request, failure, ct); return; }
        poller.Wake();
        Allocations?.MarkDirty();
        await client.ReplyAsync(request, new
        {
            changed = FleetQueueControl.ParseChanged(result.Stdout, target.Machine),
            // What it waited on as of the last poll; the next snapshot says whether the guard still holds it.
            waitingOn = target.WaitingOn,
            // Asked for, but without the window's proof: the queue may still put it back in line, and nobody would say why.
            unproven = grant is not null && FleetQueueControl.GrantRejected(result.Stdout, target.Id) ? GrantNotAccepted : null,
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
        if (FleetQueueControl.Refusal(byWindow, force, mine) is { } refusal)
        { await FailAsync(client, request, refusal, ct); return; }
        if (target.State != "waiting") { await FailAsync(client, request, "not-waiting", ct); return; }
        // An agent's is compared with what the run has now, asked of its machine: the snapshot can be a poll behind the user.
        if (!byWindow && FleetQueueControl.PrioRefusal(byWindow, force, mine, priority,
                await PriorityNowAsync(poller, target.Id, ct).ConfigureAwait(false)) is { } raise)
        { await FailAsync(client, request, raise, ct); return; }

        var result = await poller.Run(poller.Transport, FleetQueueControl.PrioArgs(target.Id, priority), FleetMachinePoller.CallTimeout, ct)
            .ConfigureAwait(false);
        if (FleetQueueControl.FailureOf(result, poller.Transport.ViaSsh) is { } failure) { await FailAsync(client, request, failure, ct); return; }
        poller.Wake();
        Allocations?.MarkDirty();
        await client.ReplyAsync(request, new { changed = FleetQueueControl.ParseChanged(result.Stdout, target.Machine) }, ct);
    }

    /// <summary>One waiting run's priority now, asked of its machine; null when the answer does not say.</summary>
    private static async Task<int?> PriorityNowAsync(FleetMachinePoller poller, string id, CancellationToken ct) =>
        (await QueueNowAsync(poller, ct).ConfigureAwait(false))?.Queues.SelectMany(q => q.Entries)
            .FirstOrDefault(e => e.Id == id && e.State == "waiting")?.Queueing?.Priority;

    /// <summary>A machine's queues, asked now; null when it gave no whole answer.</summary>
    private static async Task<TmanQueueReport?> QueueNowAsync(FleetMachinePoller poller, CancellationToken ct)
    {
        var r = await poller.Run(poller.Transport, ["queue", "--json"], FleetMachinePoller.CallTimeout, ct).ConfigureAwait(false);
        return r.ExitCode == 0 && r.Verdict(poller.Transport.ViaSsh) == "ok" ? TmanJson.ParseQueue(r.Stdout) : null;
    }

    private async Task ProjectPrioAsync(ServerClient client, JsonRpcRequest request, string repo, int priority, CancellationToken ct)
    {
        var alloc = Allocations!;
        var (holder, byWindow, refusal0) = Asker(client, request);
        if (holder is null && !byWindow) { await FailAsync(client, request, refusal0!, ct); return; }
        if (!FleetQueueControl.ValidRepo(repo)) { await FailAsync(client, request, "bad-request", ct); return; }
        var force = request.GetStringParam("force") == "user" && byWindow;
        await _projectPrio.WaitAsync(ct).ConfigureAwait(false);
        try { await ProjectPrioInTurnAsync(client, request, alloc, holder, byWindow, force, repo, priority, ct).ConfigureAwait(false); }
        finally { _projectPrio.Release(); }
    }

    private async Task ProjectPrioInTurnAsync(ServerClient client, JsonRpcRequest request, FleetAllocations alloc, FleetHolder? holder,
        bool byWindow, bool force, string repo, int priority, CancellationToken ct)
    {
        var own = holder is not null && IsCallersProject(alloc, request, holder, repo);
        // What it is now is read only for a caller whose project it is: anyone else is refused whatever it says.
        var now = own ? await PrioritiesNowAsync(alloc, repo, ct).ConfigureAwait(false) : null;
        if (FleetQueueControl.ProjectRefusal(byWindow, force, own, priority, now) is { } refusal)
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
    /// Whether the caller belongs to the project, as the daemon knows it: the project its terminal is filed under (by this
    /// daemon, or by its own host's and relayed by the window), or a live or waiting run of its own with that repo label (a folder of that name is not one).
    /// </summary>
    private bool IsCallersProject(FleetAllocations alloc, JsonRpcRequest request, FleetHolder holder, string repo)
    {
        // A holder on another host exists only through the window's onBehalfOf (HolderFor), so its daemon wrote this field;
        // a local caller's own callerProject is never read.
        var filed = holder.Host == FleetHolder.LocalHost ? ProjectOf?.Invoke(holder.ProcessId) : request.GetStringParam(CallerProjectParam);
        return string.Equals(filed, repo, StringComparison.Ordinal)
            || alloc.Snapshot().Allocations.Any(a => a.Source == "tman" && a.Repo == repo && a.RepoIsFolder != true && a.State is "waiting" or "running" or "held"
                && alloc.Poller(a.Machine)?.Last.State == "ok" && IsCallersRun(alloc, a, holder));
    }

    /// <summary>
    /// The project's priority on the hub and its waiting runs' now: asked of every machine that answers, not taken from the
    /// snapshot, which can be a poll behind what the user just set. A stale machine's waiters count with their last known
    /// priority (fleet-run on the hub may still reach them). Null when any of it cannot be read.
    /// </summary>
    private async Task<ProjectPriorities?> PrioritiesNowAsync(FleetAllocations alloc, string repo, CancellationToken ct)
    {
        if (alloc.Machines.FirstOrDefault(m => m.Role == "hub") is not { } hub || alloc.Poller(hub.Name) is not { } hubPoller) return null;
        var project = ReadPriorities(hubPoller.Transport, ct);
        var reports = await Task.WhenAll(alloc.Pollers.Where(p => p.Last.State == "ok").Select(p => QueueNowAsync(p, ct))).ConfigureAwait(false);
        if (FleetQueueControl.ProjectPriorityIn(await project.ConfigureAwait(false), repo) is not { } current || reports.Any(r => r is null)) return null;
        var waiting = reports.SelectMany(r => r!.Queues).SelectMany(q => q.Entries)
            .Where(e => e.State == "waiting" && e.Repo == repo && TmanJson.NamesRepo(e.Labels)).Select(e => e.Queueing?.Priority)
            .Concat(alloc.Snapshot().Allocations
                .Where(a => a.Source == "tman" && a.State == "waiting" && a.Repo == repo && a.RepoIsFolder != true && alloc.Poller(a.Machine)?.Last.State != "ok")
                .Select(a => a.Priority));
        return new ProjectPriorities(current, waiting.ToList());
    }

    /// <summary>
    /// The waiting tman run a per-run control names, from the snapshot (<c>machine</c> + <c>allocationId</c>), and whether it is
    /// the asker's own (<see cref="IsCallersRun"/>). Replies the refusal itself and returns no target when there is none.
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
        return (target, poller, await IsCallersRunAsync(alloc, target, holder, ct).ConfigureAwait(false), byWindow, force);
    }

    /// <summary>
    /// Whether a tman run is the asker's own, for <c>fleet.cancel</c>, <c>fleet.startNow</c>, <c>fleet.prio</c> and
    /// <c>fleet.overuseReply</c>. The asker is proven (by its token, or by the window that relayed it); names and
    /// agent sessions play no part in it.
    /// A terminal of this daemon: the one that started it (its wrap, fleet-run's <c>btproc</c> label, or the origin a nested run or a
    /// hold carries), one that provably started that one (<see cref="StartersOf"/>: an agent's <c>op start</c> is a process of its own,
    /// and its run is the agent's). A terminal on another host: the one the run's origin names, or one its
    /// daemon says started that (<see cref="FleetHolder.Started"/>) — a label alone names a process and no host.
    /// </summary>
    private bool IsCallersRun(FleetAllocations alloc, FleetAllocationWire target, FleetHolder? holder)
    {
        return holder is not null && (holder.Host == FleetHolder.LocalHost
            ? target.Owner is { ProcessId: { } op } o && o.Host == alloc.LocalMachine && IsOrStarted(op)
              || target.Labels.TryGetValue("btproc", out var bp) && IsOrStarted(bp)
              || target.Origin is { HostKey: null, ProcessId: { } from } && IsOrStarted(from)
            : holder.Started(target.Origin));

        bool IsOrStarted(string processId) => processId == holder!.ProcessId || StartersOf?.Invoke(processId).Contains(holder.ProcessId) == true;
    }

    /// <summary>The terminals that provably started a process of this daemon, nearest first (<see cref="ProcessRpcHandler.StartersOf"/>). Set by the server.</summary>
    internal Func<string, IReadOnlyList<string>>? StartersOf { get; set; }

    /// <summary>How long a relayed caller's request waits for the run's origin to be looked up.</summary>
    internal static readonly TimeSpan OriginWait = TimeSpan.FromSeconds(15);

    /// <summary>
    /// <see cref="IsCallersRun"/>, with the run's origin looked up now when a terminal on another host asks and the snapshot has
    /// none with a host: a run is traced once, and the first trace after this daemon started can be before any window was there to
    /// ask the other hosts. An origin that names a terminal of this daemon is not looked up again.
    /// </summary>
    private async Task<bool> IsCallersRunAsync(FleetAllocations alloc, FleetAllocationWire target, FleetHolder? holder, CancellationToken ct)
    {
        if (IsCallersRun(alloc, target, holder)) return true;
        if (holder is null || holder.Host == FleetHolder.LocalHost || alloc.Origins is not { } origins) return false;
        if (target.Origin is { HostKey: not null } || (target.Origin?.ProcessId is { } named && (_isLive(named) || StartersOf?.Invoke(named).Count > 0))) return false;
        try { return holder.Started(await origins.TraceNowAsync(target.Machine, target.Id).WaitAsync(OriginWait, ct).ConfigureAwait(false)); }
        catch (TimeoutException) { return false; }
    }
}
