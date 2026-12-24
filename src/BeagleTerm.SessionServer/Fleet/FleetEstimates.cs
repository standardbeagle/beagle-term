namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// When a run is expected to end or start, from what its history says and nothing else (tman's <c>predicted</c>: the
/// p90 wall time of this work on this machine, and how many runs that is from). Decided here, once, for the panel, the
/// why-line and the CLI; a run with no history gets no estimate — an estimate is never invented.
///
/// <list type="bullet">
/// <item>A running run ends at its admission plus its predicted wall time. Past that it has no end estimate (it is
/// over its usual length; the predicted length is still on the wire to say so).</item>
/// <item>A waiting run at place <c>p</c> in its queue starts when the <c>p</c>-th of the runs admitted in that queue
/// ends, unless its tman gives a start itself or says it has none (<c>expectedStartAt</c>) — an approximation that holds
/// when runs are about the same size, and only made when EVERY admitted run in the
/// queue has an end estimate (one run with no history ahead of it and there is no basis).</item>
/// </list>
/// </summary>
internal static class FleetEstimates
{
    /// <summary>The fewest past runs a prediction must come from before it is shown.</summary>
    internal const int MinRuns = 3;

    public static List<FleetAllocationWire> Apply(List<FleetAllocationWire> allocations, DateTimeOffset now)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        long? EndOf(FleetAllocationWire a) =>
            a.State is "running" or "admitted" && a.AdmittedAt is { } at && a.PredictedWallSeconds is { } w && a.PredictedRuns is >= MinRuns
                && at + (long)(w * 1000) > nowMs
                ? at + (long)(w * 1000) : null;

        // tman's own prediction (predictedEndAt / predictedStartAt, tman 0.24) is already on an allocation that has one; it stands.
        var withEnds = allocations.Select(a => a.EstimatedEndAt is null && EndOf(a) is { } end ? a with { EstimatedEndAt = end } : a).ToList();
        // Per machine and queue: the admitted runs' ends, soonest first, when every one of them has one.
        var endsByQueue = new Dictionary<(string, string?), List<long>?>();
        foreach (var g in withEnds.Where(a => a.Source == "tman" && !a.Hold && a.State is "running" or "admitted").GroupBy(a => (a.Machine, a.Queue)))
            endsByQueue[g.Key] = g.All(a => a.EstimatedEndAt is not null) ? g.Select(a => a.EstimatedEndAt!.Value).Order().ToList() : null;

        return withEnds.Select(a =>
        {
            if (a.State != "waiting" || a.SaysStart || a.EstimatedStartAt is not null || a.Position is not { } p || p <= 0) return a;
            if (!endsByQueue.TryGetValue((a.Machine, a.Queue), out var ends) || ends is null || ends.Count < p) return a;
            return a with { EstimatedStartAt = ends[p - 1] };
        }).ToList();
    }
}
