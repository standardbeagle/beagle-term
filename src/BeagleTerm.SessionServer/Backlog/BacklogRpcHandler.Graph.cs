using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary><c>backlog.graph</c>: the tasks as the picture and the list of them show it, every decision made here.</summary>
internal sealed partial class BacklogRpcHandler
{
    private const int MaxReasonChars = 300;

    /// <summary>The machines and what runs on them, from memory; none where nothing schedules work.</summary>
    internal Func<IReadOnlyList<OutlookMachine>> MachinesNow { get; set; } = () => [];

    private async Task HandleGraph(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var (ok, key) = await OptionalProjectAsync(client, request, ct);
        if (!ok) return;
        await client.ReplyAsync(request, await Task.Run(() => GraphWire(key), ct), ct);
    }

    private object GraphWire(string? project)
    {
        var all = Service.List().OrderBy(i => i.CreatedAt).ThenBy(i => i.Id, StringComparer.Ordinal).ToList();
        var sight = Service.LookAt(all);
        var waits = Service.TaskWaits(all, sight);
        var holds = BacklogTaskGraph.Holds(waits);
        var runs = RunsByTerminal();
        // What a project's task waits for in another project is shown with it: its reason would be missing.
        var shown = all.Where(i => project is null || i.Project == project).ToList();
        var ids = shown.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var w in waits.Where(w => w.Open && ids.Contains(w.To) && !ids.Contains(w.From)).DistinctBy(w => w.From).ToList()) shown.Add(all.First(i => i.Id == w.From));
        ids.UnionWith(shown.Select(i => i.Id));
        return new
        {
            at = Ms(DateTime.UtcNow),
            tasks = shown.Select(i => TaskWire(i, sight, holds.GetValueOrDefault(i.Id), i.ProcessId is { } pid ? runs.GetValueOrDefault(pid) : default)).ToArray(),
            waits = waits.Where(w => ids.Contains(w.From) && ids.Contains(w.To))
                .Select(w => new { from = w.From, to = w.To, kind = w.OnFiles ? "files" : "result", open = w.Open, files = w.Files > 0 ? w.Files : (int?)null }).ToArray(),
            chains = all.GroupBy(i => i.Project, StringComparer.Ordinal).Where(g => project is null || g.Key == project)
                .Select(g => (Project: (string?)g.Key, Ids: g.Select(i => i.Id).ToList())).Append((Project: null, Ids: [.. shown.Select(i => i.Id)]))
                .Select(g => (g.Project, Chain: BacklogTaskGraph.LongestChain(g.Ids, waits))).Where(c => c.Chain is not null)
                .Select(c => new { project = c.Project, holds = c.Chain!.Holds, ids = c.Chain.Ids }).ToArray(),
        };
    }

    private object TaskWire(BacklogItem i, BacklogService.ReadySight sight, int holds, (string Machine, OutlookRun Run) at)
    {
        var slot = Service.SlotOf(i);
        var asks = i is { State: BacklogStates.Running, ProcessId: { } pid } && (slot is { Asks: true } || Service.ActivityOf(pid) == "needs-input");
        var state = TaskStates.Of(i, Service.AsksUser(i), asks, slot is { Finished: true }, Service.WorkIsOnMain(i));
        var run = i.State == BacklogStates.Running && state != TaskStates.Finished ? at.Run : null;
        return new
        {
            id = i.Id,
            project = i.Project,
            projectName = i.ProjectName,
            title = i.Title,
            kind = TaskKinds.Of(i),
            state,
            // Of a finished one: whether its work is on main.
            solved = state == TaskStates.Finished ? i.Landing is { } landing ? landing == BacklogLanding.Landed : i.Succeeded : (bool?)null,
            reason = Cut(ReasonOf(i, state, slot, sight)),
            holds,
            agent = i.Agent,
            model = i.Model,
            priority = i.Priority,
            // Where its agent works, or will: this host, unless none was chosen. Its builds and tests may run on another machine.
            host = i.UnassignedHost ? null : Service.Host,
            run = run is null ? null : new { machine = at.Machine, state = run.State, label = run.Label, waitingOn = Cut(run.WaitingOn), startsAt = run.ExpectedStartAt, endsAt = run.ExpectedEndAt },
            needsKind = i.Plan?.Needs?.Kind,
            createdAt = Ms(i.CreatedAt),
            startedAt = i.StartedAt is { } started ? Ms(started) : (long?)null,
            endedAt = (i.EndedAt ?? (state is TaskStates.Finished or TaskStates.Landing ? slot?.Since : null)) is { } ended ? Ms(ended) : (long?)null,
            difference = state is TaskStates.Finished or TaskStates.Landing && PlanDifference.Of(i, Service.SharedIn(Service.RepositoryOf(i))) is { } d
                ? new { unplanned = d.Unplanned, unplannedTotal = d.UnplannedTotal, untouched = d.Untouched, untouchedTotal = d.UntouchedTotal } : null,
        };
    }

    /// <summary>Why it is not further, in the words its row in the backlog shows.</summary>
    private string? ReasonOf(BacklogItem i, string state, BacklogSlot? slot, BacklogService.ReadySight sight) => state switch
    {
        TaskStates.Waits or TaskStates.Ready => WhyWaits(i, sight),
        TaskStates.NeedsYou when i.IsWaiting => WhyWaits(i, sight),
        TaskStates.NeedsYou => Service.UnclosedText(i) ?? i.NotBegun?.Screen?.Text ?? slot?.Text ?? i.Reason,
        _ => null,
    };

    /// <summary>What each terminal has on a machine now: of several, one that runs before one that waits.</summary>
    private Dictionary<string, (string Machine, OutlookRun Run)> RunsByTerminal() => MachinesNow()
        .SelectMany(m => m.Runs.Where(r => r is { State: not OutlookRunStates.Held, Terminal.ProcessId: not null }).Select(r => (Machine: m.Name, Run: r)))
        .GroupBy(x => x.Run.Terminal!.ProcessId!, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.OrderBy(x => x.Run.State == OutlookRunStates.Running ? 0 : 1).First(), StringComparer.Ordinal);

    private static string? Cut(string? text) => text is { Length: > MaxReasonChars } ? text[..MaxReasonChars] + "…" : text;
}
