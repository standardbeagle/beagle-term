namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// When a run is expected to end or start, from what its history says and nothing else (tman's <c>predicted</c>: the
/// p90 wall time of this work on this machine, and how many runs that is from). Decided here, once, for the panel, the
/// why-line and the CLI; a run with no history gets no estimate — an estimate is never invented.
///
/// <list type="bullet">
/// <item>A running run ends at its admission plus its predicted wall time. Past that it has no end estimate (it is
/// over its usual length; the predicted length is still on the wire to say so).</item>
/// <item>tman's own end (<c>predictedEndAt</c>) is taken over ours, but only while the run's history still speaks: to a run
/// without one, or past its usual length, tman gives its age again as the rest, so the end moved away as fast as the
/// clock ("~5m left" for as long as it ran).</item>
/// <item>A waiting run at place <c>p</c> in its queue starts when the <c>p</c>-th of the runs admitted in that queue
/// ends, unless its tman gives a start itself or says it has none (<c>expectedStartAt</c>) — an approximation that holds
/// when runs are about the same size, and only made when EVERY admitted run in the
/// queue has an end estimate (<see cref="QueuesWithoutBasis"/>). An older tman's start is the same guess, and goes with it.</item>
/// <item>A service runs until somebody stops it: it has no usual length and no end, whatever tman predicts from earlier starts.</item>
/// </list>
/// </summary>
internal static class FleetEstimates
{
    /// <summary>The fewest past runs a prediction must come from before it is shown.</summary>
    internal const int MinRuns = 3;

    /// <summary>When a run of the usual length (p90) would end; null for a service, and without enough history to say.</summary>
    internal static long? UsualEndOf(FleetAllocationWire a) =>
        !a.Service && a.AdmittedAt is { } at && a.PredictedWallSeconds is { } w && a.PredictedRuns is >= MinRuns ? at + (long)(w * 1000) : null;

    /// <summary>
    /// The queues, by machine, where a start is anybody's guess: something under way there has no end, being a hold, a service or a run whose
    /// history says none.
    /// </summary>
    internal static HashSet<(string Machine, string? Queue)> QueuesWithoutBasis(IEnumerable<FleetAllocationWire> allocations, DateTimeOffset now) =>
        allocations.Where(a => a.Source == "tman" && a.TmanParentId is null && a.State is not ("waiting" or "queued" or "exited")
                && (a.Hold || a.Service || !(UsualEndOf(a) > now.ToUnixTimeMilliseconds())))
            .Select(a => (a.Machine, a.Queue)).ToHashSet();

    public static List<FleetAllocationWire> Apply(List<FleetAllocationWire> allocations, DateTimeOffset now)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        // tman's own prediction (predictedEndAt / predictedStartAt, tman 0.24) is already on an allocation that has one.
        // Too few runs say no usual length either ("past its usual 5m", from one run).
        var spoken = allocations.Select(a => a.Service ? a with { PredictedWallSeconds = null, PredictedRuns = null, EstimatedEndAt = null, PastUsual = null }
            : a.PredictedRuns is not >= MinRuns ? a with { PredictedWallSeconds = null, PredictedRuns = null } : a);
        var withEnds = spoken.Select(a => a.State is not ("running" or "admitted" or "held") ? a
            : UsualEndOf(a) is not { } end ? a with { EstimatedEndAt = null }
            : end > nowMs ? a with { EstimatedEndAt = a.EstimatedEndAt ?? end }
            : a with { EstimatedEndAt = null, PastUsual = true }).ToList();
        var noBasis = QueuesWithoutBasis(withEnds, now);
        // Per machine and queue: the admitted runs' ends, soonest first, when every one of them has one.
        var endsByQueue = new Dictionary<(string, string?), List<long>>();
        foreach (var g in withEnds.Where(a => a.Source == "tman" && !a.Hold && a.State is "running" or "admitted").GroupBy(a => (a.Machine, a.Queue)))
            if (g.All(a => a.EstimatedEndAt is not null)) endsByQueue[g.Key] = g.Select(a => a.EstimatedEndAt!.Value).Order().ToList();

        return withEnds.Select(a =>
        {
            if (a.State != "waiting" || a.SaysStart) return a;
            if (noBasis.Contains((a.Machine, a.Queue))) return a with { EstimatedStartAt = null };
            if (a.EstimatedStartAt is not null || a.Position is not { } p || p <= 0) return a;
            if (!endsByQueue.TryGetValue((a.Machine, a.Queue), out var ends) || ends.Count < p) return a;
            return a with { EstimatedStartAt = ends[p - 1] };
        }).ToList();
    }
}
