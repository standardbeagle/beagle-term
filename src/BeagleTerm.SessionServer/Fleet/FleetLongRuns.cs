using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The time half of the over-use check. A run can stay inside its booking and still hold the line up: it was booked for the
/// few minutes its history shows and runs for an hour. <see cref="FleetOveruse"/> judges cores and memory only, so nobody
/// was told. Here the terminal that started such a run gets ONE note, once the run has taken <see cref="Factor"/> times its
/// predicted time and other work has been kept out by it (tests/Statewalk/models/long-run-note.kdl). It asks nothing back, never asks the user and never ends a run.
/// Ticked by <see cref="FleetOveruse"/>, one tick at a time.
/// </summary>
internal sealed class FleetLongRuns(IFleetOveruseHost host)
{
    internal const double Factor = 3;
    /// <summary>A short run three times over is still short: nobody is told before it has run this long.</summary>
    internal static readonly TimeSpan Least = TimeSpan.FromMinutes(10);
    /// <summary>Fewer past runs than this are no history to hold a run to.</summary>
    internal const int LeastRuns = 3;
    private const double MostSeconds = 30 * 86400;   // a prediction is another program's number: whatever it says must fit a TimeSpan
    /// <summary>A note that reached nobody is tried again this often, this many times in all.</summary>
    internal static readonly TimeSpan RetryEvery = TimeSpan.FromMinutes(1);
    internal const int Tries = 5;

    private sealed class Note { public int Tried; public DateTimeOffset At; public bool Done, Traced; public OveruseTrace? Trace; }

    private readonly Dictionary<string, Note> _notes = new(StringComparer.Ordinal);

    /// <summary>How long a run may take before it counts as far over its prediction, or null when its history says too little.</summary>
    internal static TimeSpan? LimitOf(FleetAllocationWire run) =>
        run is { PredictedWallSeconds: > 0 and var wall, PredictedRuns: >= LeastRuns }
            ? TimeSpan.FromSeconds(Math.Clamp(wall * Factor, Least.TotalSeconds, MostSeconds)) : null;

    /// <summary>
    /// The waiters this run keeps out: in its queue for <see cref="OveruseRule.WaitLimit"/> or longer, without room now, and
    /// with room if this run were gone. Where the queue admits by measure that gives back what the run uses and may still take, not
    /// what it booked. A queue shut by its pressure guard is held by the memory in use, which is the over-use check's to judge.
    /// Longest wait first.
    /// </summary>
    internal static IReadOnlyList<FleetAllocationWire> KeptOutBy(FleetAllocationWire run, FleetSnapshotWire snap, DateTimeOffset now)
    {
        var machine = snap.Machines.FirstOrDefault(m => string.Equals(m.Name, run.Machine, StringComparison.OrdinalIgnoreCase));
        if (machine?.Queues.FirstOrDefault(q => string.Equals(q.Name, run.Queue, StringComparison.Ordinal)) is not { } queue) return [];
        if (queue.Measured is { Mode: "on", Closed: not null }) return [];
        var (cores, mem) = queue.Measured is { Mode: "on", FreeCores: not null, FreeMemMb: not null }
            ? (run.CurrentCores ?? 0, (run.CurrentMemMb ?? 0) + (run.ToComeMb ?? 0)) : (run.Cores ?? 0, run.MemMb ?? 0);
        var before = (now - OveruseRule.WaitLimit).ToUnixTimeMilliseconds();
        return snap.Allocations
            .Where(a => a.Source == "tman" && a.State == "waiting" && a.QueuedAt is { } at && at <= before
                && string.Equals(a.Machine, run.Machine, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Queue, run.Queue, StringComparison.Ordinal)
                && OveruseRule.KeptOut(a, queue, cores, mem, coresOver: true, memOver: true))
            .OrderBy(a => a.QueuedAt).ToList();
    }

    internal async Task TickAsync(FleetSnapshotWire snap, DateTimeOffset now, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // A machine that did not answer may still be listed with its last runs: some of them can be over by now.
        var answered = snap.Machines.Where(m => m.State == "ok").Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var run in snap.Allocations)
        {
            if (!answered.Contains(run.Machine) || !OveruseRule.Eligible(run) || run.Service || run.TmanParentId is not null || run.TmanId is not { } id || run.AdmittedAt is not { } admitted) continue;
            var key = run.Machine + "/" + id;
            seen.Add(key);
            var ran = now - DateTimeOffset.FromUnixTimeMilliseconds(admitted);
            if (LimitOf(run) is not { } limit || ran < limit) continue;
            var note = _notes.GetValueOrDefault(key);
            if (note is { Done: true } || (note is not null && now - note.At < RetryEvery)) continue;
            var kept = KeptOutBy(run, snap, now);
            if (kept.Count == 0) continue;

            _notes[key] = note ??= new Note();
            note.At = now;
            note.Tried++;
            var told = await TellAsync(note, run, id, snap, Text(run, id, ran, kept, now), ct).ConfigureAwait(false);
            note.Done = told is not null || note.Tried >= Tries;
            if (!note.Done) continue;
            ServerLog.Log($"fleet.overuse: {id} on {run.Machine} ran {Min(ran)} against {Min(TimeSpan.FromSeconds(run.PredictedWallSeconds!.Value))} predicted, "
                + $"{kept.Count} kept out: {(told is null ? "nobody could be told" : "told " + told)}");
            host.Emit(FleetOveruse.EventType, null, new { state = told is null ? "long-run-untold" : "long-run-told", machine = run.Machine, runId = id, name = run.Name, ranSeconds = (long)ran.TotalSeconds, predictedSeconds = run.PredictedWallSeconds, keptOut = kept.Count });
        }
        // A run that is not listed any more is over, unless its machine gave no answer: then nothing is known, and it must not be told twice.
        foreach (var key in _notes.Keys.Where(k => !seen.Contains(k) && answered.Contains(k[..k.IndexOf('/', StringComparison.Ordinal)])).ToList())
            _notes.Remove(key);
    }

    /// <summary>
    /// Tells the terminal that started the run, typed when it is idle, else in its mailbox. Who was told, or null. A note handed over
    /// to another host with no word whether it arrived counts as told: a second one could be the same note twice.
    /// </summary>
    private async Task<string?> TellAsync(Note note, FleetAllocationWire run, string id, FleetSnapshotWire snap, string text, CancellationToken ct)
    {
        try
        {
            var (owner, how) = FleetOveruse.ResolveOwner(run, snap.Agents, FleetOveruse.LocalMachineOf(snap), p => host.ActivityOf(p) is not null);
            if (owner is null || how == "name")
            {
                // A name is a guess: a terminal of another host can carry the same one. Where the run came from goes first. The lookup is made once;
                // an origin the snapshot gains later costs none.
                if (note.Trace?.ProcessId is null && (!note.Traced || run.Origin is not null))
                {
                    note.Traced = true;
                    note.Trace = await FleetOveruse.TraceRunAsync(host, run.Machine, id, run.Origin, ct).ConfigureAwait(false);
                }
                if (note.Trace is { Local: false, HostKey: { } hk, ProcessId: { } rp })
                    return await host.SendRemoteAsync(hk, rp, text, ct).ConfigureAwait(false) != false ? hk + "/" + rp : null;
                owner = note.Trace?.ProcessId ?? owner;
            }
            if (owner is null) return null;
            owner = host.AgentOver(owner);
            if (host.ActivityOf(owner) == ActivityClassifier.Idle && await host.SendAsync(owner, text, typed: true, ct).ConfigureAwait(false)) return owner;
            return await host.SendAsync(owner, text, typed: false, ct).ConfigureAwait(false) ? owner : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"fleet.overuse: the note about {id} failed: {ex.GetType().Name}");
            return null;
        }
    }

    internal static string Text(FleetAllocationWire run, string id, TimeSpan ran, IReadOnlyList<FleetAllocationWire> kept, DateTimeOffset now)
    {
        var first = kept[0];
        var name = first.Labels.GetValueOrDefault("agent") ?? first.Name ?? first.TmanId;
        return $"BeagleTerm: your tman run '{run.Labels.GetValueOrDefault("agent") ?? run.Name ?? id}' ({id}) on {run.Machine} has run {Min(ran)}; "
            + $"{run.PredictedRuns} earlier runs of it predicted {Min(TimeSpan.FromSeconds(run.PredictedWallSeconds!.Value))}. "
            + $"{(kept.Count == 1 ? "1 run waits" : $"{kept.Count} runs wait")} for the room it holds, the longest, '{name}', for {Min(now - DateTimeOffset.FromUnixTimeMilliseconds(first.QueuedAt!.Value))}. "
            + "Check that it still makes progress. If it does, let it finish. If it is stuck, or no longer needed, end it "
            + $"(tman kill {id} on {run.Machine}, or bctl fleet cancel {id} --machine {run.Machine}). If it now does more than its earlier runs, "
            + "split it into separate runs next time. No answer is needed.";
    }

    private static string Min(TimeSpan t) => $"{Math.Max(1, (int)Math.Round(t.TotalMinutes))} min";
}
