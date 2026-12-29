using BeagleTerm.Utilities;
namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// A run counted into an hour, kept while that hour can still gain runs: the dedupe key and its wait. A cancelled run
/// and a wrapper counted under its inner run are listed too (with no wait), so a re-read counts them nothing either.
/// </summary>
/// <param name="Split">Whether what the run booked was sorted into measured and not (<see cref="FleetRunHour.UnmeasuredCoreSeconds"/>);
/// null in an hour saved before that was done, which the next listing that still has the run puts right.</param>
internal sealed record FleetRunSeen(string Id, double? Wait, bool? Split = null);

/// <summary>
/// One machine's finished runs in one hour (UTC, by when each run ENDED): the history's unit. Everything a
/// day's efficiency is made of is a sum, except the queue-wait percentiles — so the waits are also kept as
/// a histogram (<see cref="FleetRunWaits"/>), which merges into a day's p50/p90 exactly to its bucket.
/// <see cref="Open"/> lists the runs counted while the hour may still gain one (see <see cref="FleetRunHistory.AcceptWindow"/>);
/// it is what makes a re-read count nothing twice, and it is dropped once the hour can no longer change.
/// </summary>
internal sealed class FleetRunHour
{
    public string Machine { get; set; } = "";
    public string Host { get; set; } = "";
    /// <summary>The hour's start, Unix ms (UTC).</summary>
    public long Hour { get; set; }
    public int Runs { get; set; }
    /// <summary>Runs per kind label (<c>build</c>, <c>test</c>, <c>lint</c>, <c>e2e</c>, <c>review</c>, <c>ci</c>, <c>job</c>, <c>other</c>).</summary>
    public Dictionary<string, int> Kinds { get; set; } = new(StringComparer.Ordinal);
    /// <summary>
    /// Fleet faults: on a classified hour (<see cref="OutcomeVersion"/> ≥ 1) exactly <see cref="InfraFailures"/> +
    /// <see cref="CancelledBySystem"/>; on an older hour, every nonzero exit and tman-imposed end alike — a test
    /// failure among them — which is why such hours are reported as unclassified rather than split after the fact.
    /// </summary>
    public int Failures { get; set; }
    /// <summary>1 once every run in the hour was counted by outcome (<see cref="FleetRunOutcome"/>); 0 for an hour from before.</summary>
    public int OutcomeVersion { get; set; }
    /// <summary>
    /// Whether containers' standing holds were left out while this hour was counted. An hour from before (false) may count
    /// each hold that ended as an <c>other</c> run; nothing kept says which, so its number is an upper bound and is said to be one.
    /// </summary>
    public bool HoldsLeftOut { get; set; }
    /// <summary>Runs that passed (exit 0, a released hold).</summary>
    public int Passed { get; set; }
    /// <summary>Runs whose code under test failed (<c>failed-verdict</c>): the work's result, a success for the fleet.</summary>
    public int Verdicts { get; set; }
    /// <summary>Runs the fleet failed (<c>infra-failed</c>), and why, by cause (bounded: <see cref="FleetRunHistory.MaxCauses"/>).</summary>
    public int InfraFailures { get; set; }
    public Dictionary<string, int> InfraCauses { get; set; } = new(StringComparer.Ordinal);
    /// <summary>
    /// Cancelled outcomes by who cancelled: the owner, the system (its caller gone while it queued — a fleet fault),
    /// or a relocation (moved to another runner; the work went on). They cover the never-started <see cref="Cancelled"/>
    /// ones and runs that started and were then stopped (those are also in <see cref="Runs"/>).
    /// </summary>
    public int CancelledByOwner { get; set; }
    public int CancelledBySystem { get; set; }
    public int Relocated { get; set; }
    /// <summary>Runs whose end proves nothing either way (a crash signal, an exit tman never saw). Never a failure.</summary>
    public int Unknown { get; set; }
    /// <summary>Σ booked MB × wall and Σ peak MB × wall over the runs that reported both: how much memory bookings overstate use.</summary>
    public double BookedMemMbSeconds { get; set; }
    public double PeakMemMbSeconds { get; set; }
    /// <summary>
    /// Runs that ended while still queued, before anything started for them (<see cref="TmanRunRecord.Cancelled"/>):
    /// counted here alone — not in <see cref="Runs"/>, the kinds, the failures, the cpu or the waits.
    /// </summary>
    public int Cancelled { get; set; }
    public double CpuSeconds { get; set; }
    /// <summary>
    /// The part of <see cref="CpuSeconds"/> that runs which ended in this hour used in earlier ones, by hour (Unix ms), each run's CPU
    /// taken as spread evenly over its time: a day's use is what ran in it, and not all of what ended in it. Null when no run began
    /// earlier, and in hours saved before this was kept.
    /// </summary>
    public Dictionary<long, double>? CpuBefore { get; set; }
    public double WallSeconds { get; set; }
    /// <summary>Σ booked cores × wall: what the runs held, against <see cref="CpuSeconds"/>, what they used.</summary>
    public double BookedCoreSeconds { get; set; }
    /// <summary>
    /// The part of <see cref="BookedCoreSeconds"/> booked for work whose use tman could not see (<see cref="TmanRunRecord.Measured"/>),
    /// and how many runs that is. Their CPU is not in <see cref="CpuSeconds"/>, nor their memory in the two memory sums: a booking is
    /// compared with a use only where there is one.
    /// </summary>
    public double UnmeasuredCoreSeconds { get; set; }
    public int UnmeasuredRuns { get; set; }
    /// <summary>The machine's cores when it was last read (tman's <c>host.cores</c>).</summary>
    public double? CapacityCores { get; set; }
    /// <summary>Runs that queued (have a wait); the percentiles are over these.</summary>
    public int Waited { get; set; }
    public int[] WaitHist { get; set; } = new int[FleetRunWaits.Buckets];
    public double WaitP50 { get; set; }
    public double WaitP90 { get; set; }
    public double WaitMax { get; set; }
    public List<FleetRunSeen>? Open { get; set; }

    public FleetRunHour Copy()
    {
        var c = (FleetRunHour)MemberwiseClone();
        c.Kinds = new Dictionary<string, int>(Kinds, StringComparer.Ordinal);
        c.InfraCauses = new Dictionary<string, int>(InfraCauses, StringComparer.Ordinal);
        c.CpuBefore = CpuBefore is null ? null : new Dictionary<long, double>(CpuBefore);
        c.WaitHist = (int[])WaitHist.Clone();
        c.Open = Open?.ToList();
        return c;
    }
}

/// <summary>Queue-wait statistics: exact nearest-rank percentiles, and the fixed histogram a day's are merged from.</summary>
internal static class FleetRunWaits
{
    /// <summary>Upper bounds (seconds, exclusive) of every bucket but the last; bucket 0 is "no wait" (under half a second).</summary>
    public static readonly double[] Edges = [0.5, 5, 15, 30, 60, 120, 300, 600, 1200, 1800, 3600, 7200];
    public static int Buckets => Edges.Length + 1;

    public static int BucketOf(double wait)
    {
        for (var i = 0; i < Edges.Length; i++) if (wait < Edges[i]) return i;
        return Edges.Length;
    }

    /// <summary>The nearest-rank <paramref name="p"/>th percentile of sorted values (0 for none).</summary>
    public static double Percentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        var rank = (int)Math.Ceiling(p / 100.0 * sorted.Count);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }

    /// <summary>
    /// The <paramref name="p"/>th percentile from a histogram: the nearest-rank bucket, interpolated linearly
    /// inside it and never above <paramref name="max"/> (the largest wait seen). Bucket 0 reads as 0 — no wait.
    /// </summary>
    public static double Percentile(IReadOnlyList<int> hist, double p, double max)
    {
        long total = 0;
        foreach (var n in hist) total += n;
        if (total == 0) return 0;
        var rank = Math.Max(1, (long)Math.Ceiling(p / 100.0 * total));
        long cum = 0;
        for (var b = 0; b < hist.Count; b++)
        {
            if (hist[b] == 0) continue;
            if (cum + hist[b] >= rank)
            {
                if (b == 0) return 0;
                var lo = Edges[b - 1];
                var hi = b < Edges.Length ? Math.Min(Edges[b], Math.Max(lo, max)) : Math.Max(lo, max);
                var v = lo + (double)(rank - cum) / hist[b] * (hi - lo);
                return Math.Min(v, Math.Max(max, 0));
            }
            cum += hist[b];
        }
        return max;
    }
}

/// <summary>
/// The daemon's history of the fleet's builds, tests and CI (docs/features/fleet-allocation.md, "Run history"):
/// one <see cref="FleetRunHour"/> per machine per hour, filled from each machine's tman records by
/// <see cref="Ingest"/> and bounded in age and count. Only the aggregating daemon keeps it.
/// <para>
/// <b>Idempotent by run id.</b> tman keeps its records about a day, and they are read again every few
/// minutes. A run is counted once: into the hour it ended in, whose <see cref="FleetRunHour.Open"/> list
/// names it. A record that ended before <see cref="AcceptWindow"/> ago is never counted — by then its hour
/// has dropped its list — so a tman that keeps records longer (a hub keeps weeks) cannot be counted twice,
/// and one that pruned a record already counted changes nothing: counting only adds.
/// </para>
/// <para>
/// <b>What is a run:</b> a finished tman run or hold that is work — not an agent's slot (<c>agent</c>/<c>subagent</c>
/// kinds, the <c>agents</c> queue), not a service (a dev server is not a build), and not nested inside
/// another tman run (its cpu is its parent's already).
/// </para>
/// <para>
/// <b>Outcomes, not "failures".</b> Each run is counted by its <see cref="RunOutcome"/>: a failing test is a
/// <c>failed-verdict</c> — the fleet did its job — and only <c>infra-failed</c> and system-cancelled runs are the
/// fleet's faults (<see cref="FleetRunHour.Failures"/>).
/// </para>
/// <para>
/// <b>Not a failure: a cancelled run.</b> One that ended while still queued — fleet-run moving or withdrawing it,
/// its caller or runner gone — ran nothing. It is counted in <see cref="FleetRunHour.Cancelled"/> only.
/// </para>
/// <para>
/// <b>One piece of work, one run.</b> A wrapper that starts its work as a tman run of its own, un-nested so the work
/// queues for its own booking (five's <c>./test</c> around <c>test-run</c>), leaves two records; the inner one names
/// the wrapper (<c>wrapperId</c>, tman 0.23's <c>TMAN_WRAPPER_RUN</c>). The inner run is the work and is counted;
/// the wrapper it names is not. A wrapper named only by a run still live is left for a later read, so a wrapper that
/// ends first is not counted while its work runs on.
/// </para>
/// </summary>
internal sealed class FleetRunHistory
{
    /// <summary>How old a finished run may be and still be counted; also how long an hour keeps its run ids.</summary>
    internal static readonly TimeSpan AcceptWindow = TimeSpan.FromDays(7);
    /// <summary>A record that claims to end this far after our clock is a broken clock, not a run.</summary>
    internal static readonly TimeSpan ClockSkew = TimeSpan.FromHours(1);
    /// <summary>How long hours are kept.</summary>
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(400);
    /// <summary>Hours kept at most, whatever their age (64 machines busy every hour for 400 days is under it).</summary>
    internal const int MaxRows = 100_000;
    /// <summary>Runs one machine-hour counts at most; past it a run is skipped (and said), never half-counted.</summary>
    internal const int MaxRunsPerHour = 5_000;

    /// <summary>Distinct infra causes one hour keeps; past it a cause is counted under <c>other</c>.</summary>
    internal const int MaxCauses = 24;

    private readonly object _gate = new();
    private readonly Dictionary<string, FleetRunHour> _rows = new(StringComparer.Ordinal);

    /// <summary>What one <see cref="Ingest"/> did.</summary>
    internal readonly record struct IngestResult(int Added, int AlreadyCounted, int TooOld, int Skipped, int Cancelled = 0, int Wrapped = 0, int Split = 0, int Future = 0)
    {
        public bool Changed => Added > 0 || Cancelled > 0 || Wrapped > 0 || Split > 0;
    }

    private static string Key(string machine, long hour) => machine.ToLowerInvariant() + "|" + hour;

    internal static long HourOf(DateTimeOffset t)
    {
        var ms = t.ToUnixTimeMilliseconds();
        const long hourMs = 3_600_000;
        return ms - (((ms % hourMs) + hourMs) % hourMs);
    }

    /// <summary>Whether a finished record is work the history counts.</summary>
    internal static bool Counts(TmanRunRecord r) => Counts(r.Service, r.Nested, r.Hold, r.Labels, r.Queue);

    /// <summary>The same rule for a run still under way (<see cref="FleetHostNow"/>).</summary>
    internal static bool Counts(bool service, bool nested, bool hold, IReadOnlyDictionary<string, string> labels, string? queue) =>
        !service && !nested && !FleetLiveRuns.IsStandingHold(hold, labels) && labels.GetValueOrDefault("kind") is not ("agent" or "subagent") && queue != FleetAllocations.AgentsQueue;

    /// <summary>A fault of the fleet's own (<see cref="RunOutcome.Alerts"/>) — never a failing test.</summary>
    internal static bool Failed(TmanRunRecord r) => r.Outcome.Alerts;

    // One outcome into an hour's counters. A cancelled run is counted by who cancelled it whether or not it ran.
    private static void CountOutcome(FleetRunHour row, RunOutcome o)
    {
        switch (o.Outcome)
        {
            case RunOutcome.Passed: row.Passed++; break;
            case RunOutcome.FailedVerdict: row.Verdicts++; break;
            case RunOutcome.InfraFailed:
                row.InfraFailures++;
                var cause = o.Cause ?? "unspecified";
                if (!row.InfraCauses.ContainsKey(cause) && row.InfraCauses.Count >= MaxCauses - 1) cause = "other";
                row.InfraCauses[cause] = row.InfraCauses.GetValueOrDefault(cause) + 1;
                break;
            case RunOutcome.Cancelled:
                if (o.CancelledBy == RunOutcome.BySystem) row.CancelledBySystem++;
                else if (o.CancelledBy == RunOutcome.ByRelocated) row.Relocated++;
                else row.CancelledByOwner++;
                break;
            default: row.Unknown++; break;
        }
        if (o.Alerts) row.Failures++;
    }

    /// <summary>
    /// The runs a listing's counted work names as its wrapper: each is the same work as the run naming it, which is
    /// counted instead. Only a finished run that did work names one — a cancelled inner run leaves the wrapper the
    /// only record of what happened.
    /// </summary>
    internal static HashSet<string> WrappersOf(IEnumerable<TmanRunRecord> records) =>
        records.Where(r => Counts(r) && !r.Cancelled && r.WrapperId is not null && r.WrapperId != r.Id)
            .Select(r => r.WrapperId!).ToHashSet(StringComparer.Ordinal);

    /// <summary>The kind a run is counted under: its kind label when it is one shown, <c>ci</c> for a CI runner's, else <c>other</c>.</summary>
    internal static string KindKey(TmanRunRecord r)
    {
        if (FleetLiveRuns.GroupOfKind(r.Kind, r.Labels) == "ci") return "ci";
        return r.Kind is { } k && FleetKinds.Shown.Contains(k) && k is not ("agent" or "subagent") ? k : "other";
    }

    /// <summary>
    /// Counts the finished runs of one machine's listing that are not counted yet. <paramref name="capacityCores"/>
    /// is the machine's cores now (recorded on each hour it touches). <paramref name="wrappersOfLiveRuns"/> is the
    /// wrapper ids the listing's live runs name (<see cref="TmanRunListing"/>): such a wrapper waits for its work to
    /// end. Then closes hours past the window and applies the bounds.
    /// </summary>
    public IngestResult Ingest(string machine, string host, double? capacityCores, IReadOnlyList<TmanRunRecord> records, DateTimeOffset now,
        IReadOnlySet<string>? wrappersOfLiveRuns = null)
    {
        var horizon = now - AcceptWindow;
        var wrapped = WrappersOf(records);
        int added = 0, already = 0, old = 0, skipped = 0, cancelled = 0, wrappers = 0, split = 0, future = 0;
        lock (_gate)
        {
            var touched = new HashSet<FleetRunHour>();
            var seen = new Dictionary<FleetRunHour, Dictionary<string, int>>();   // each listed run's place in the hour's list
            foreach (var r in records)
            {
                if (!Counts(r)) continue;
                if (r.EndedAt > now + ClockSkew) { future++; continue; }
                if (r.EndedAt <= horizon) { old++; continue; }
                var hour = HourOf(r.EndedAt);
                var key = Key(machine, hour);
                if (!_rows.TryGetValue(key, out var row))
                {
                    row = new FleetRunHour { Machine = machine, Host = host, Hour = hour, Open = [], OutcomeVersion = 1, HoldsLeftOut = true };
                    _rows[key] = row;
                }
                if (row.Open is null) { old++; continue; }
                if (!seen.TryGetValue(row, out var ids)) seen[row] = ids = row.Open.Select((o, i) => (o.Id, i)).DistinctBy(x => x.Id).ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);
                if (ids.TryGetValue(r.Id, out var at))
                {
                    already++;
                    if (row.Open[at] is { Split: null } seenBefore)
                    {
                        row.Open[at] = seenBefore with { Split = true };
                        split++;
                        // It was counted as if its use were known: that is taken back. (A cancelled run, and one that only wraps another, booked nothing.)
                        if (!r.Measured && !r.Cancelled && !wrapped.Contains(r.Id))
                        {
                            CountUnmeasured(row, r);
                            row.CpuSeconds = Math.Round(Math.Max(0, row.CpuSeconds - r.CpuSeconds), 3);   // no dust: a sliver of CPU would make a ratio
                            if (r.AdmittedMemMb is { } b && r.PeakMemMb is { } p)
                            {
                                row.BookedMemMbSeconds = Math.Max(0, row.BookedMemMbSeconds - b * r.Wall);
                                row.PeakMemMbSeconds = Math.Max(0, row.PeakMemMbSeconds - p * r.Wall);
                            }
                        }
                    }
                    continue;
                }
                var isWrapper = wrapped.Contains(r.Id);
                // its work is still running: counted (as that work) once it ends, so nothing is decided yet
                if (!isWrapper && wrappersOfLiveRuns?.Contains(r.Id) == true) continue;
                if (row.Open.Count >= MaxRunsPerHour) { skipped++; continue; }

                ids[r.Id] = row.Open.Count;
                if (isWrapper || r.Cancelled)
                {
                    // listed so a re-read finds it counted; no wait — neither is a run of its own that queued
                    row.Open.Add(new FleetRunSeen(r.Id, null, true));
                    if (isWrapper) wrappers++;
                    else
                    {
                        row.Cancelled++;
                        cancelled++;
                        // never started: counted by who cancelled it (a released never-started hold is its owner's end)
                        var o = r.Outcome;
                        CountOutcome(row, o.Outcome == RunOutcome.Cancelled ? o : new RunOutcome(RunOutcome.Cancelled, o.Cause, RunOutcome.ByOwner));
                    }
                    row.Host = host;
                    touched.Add(row);
                    continue;
                }
                var wait = r.WaitSeconds;
                row.Open.Add(new FleetRunSeen(r.Id, wait is { } w ? Math.Round(w, 3) : null, true));
                row.Runs++;
                var kind = KindKey(r);
                row.Kinds[kind] = row.Kinds.GetValueOrDefault(kind) + 1;
                CountOutcome(row, r.Outcome);
                var wall = r.Wall;
                if (!r.Measured) CountUnmeasured(row, r);
                if (r.Measured && r.AdmittedMemMb is { } bm && r.PeakMemMb is { } pm && wall > 0)
                {
                    row.BookedMemMbSeconds = row.BookedMemMbSeconds + bm * wall;
                    row.PeakMemMbSeconds = row.PeakMemMbSeconds + pm * wall;
                }
                if (r.Measured)
                {
                    row.CpuSeconds = row.CpuSeconds + r.CpuSeconds;
                    NoteCpuBefore(row, r);
                }
                row.WallSeconds = row.WallSeconds + wall;
                row.BookedCoreSeconds = row.BookedCoreSeconds + BookedSeconds(r);
                if (wait is { } wv)
                {
                    row.Waited++;
                    row.WaitHist[FleetRunWaits.BucketOf(wv)]++;
                }
                row.Host = host;
                if (capacityCores is { } cap && cap > 0) row.CapacityCores = cap;
                touched.Add(row);
                added++;
            }
            foreach (var row in touched) Recompute(row);
            // A row made for a run that was then not counted holds nothing; one that lists a cancelled run or a
            // wrapper is kept, or the next read would count them again.
            foreach (var (key, row) in _rows.Where(kv => kv.Value.Runs == 0 && kv.Value.Cancelled == 0 && kv.Value.Open is { Count: 0 }).ToList())
                _rows.Remove(key);
            MaintainLocked(now);
        }
        return new IngestResult(added, already, old, skipped, cancelled, wrappers, split, future);
    }

    private static double BookedSeconds(TmanRunRecord r) => (r.AdmittedCores is { } c && c > 0 ? c : 0) * r.Wall;

    // Not further back than AcceptWindow: what a longer run used before that stays in the hour it ended in.
    private static void NoteCpuBefore(FleetRunHour row, TmanRunRecord r)
    {
        if (r.CpuSeconds <= 0 || r.Wall <= 0) return;
        const long hourMs = 3_600_000;
        var perMs = r.CpuSeconds / (r.Wall * 1000);
        var start = r.EndedAt.ToUnixTimeMilliseconds() - r.Wall * 1000;
        var oldest = row.Hour - (long)AcceptWindow.TotalMilliseconds;
        for (var hour = row.Hour - hourMs; hour >= oldest && hour + hourMs > start; hour -= hourMs)
        {
            row.CpuBefore ??= [];
            row.CpuBefore[hour] = row.CpuBefore.GetValueOrDefault(hour) + (hour + hourMs - Math.Max(hour, start)) * perMs;
        }
    }

    private static void CountUnmeasured(FleetRunHour row, TmanRunRecord r)
    {
        row.UnmeasuredRuns++;
        row.UnmeasuredCoreSeconds = row.UnmeasuredCoreSeconds + BookedSeconds(r);
    }

    // The exact percentiles of an hour, from the waits it still lists; an hour that dropped its list keeps what it had.
    private static void Recompute(FleetRunHour row)
    {
        if (row.Open is null) return;
        var waits = row.Open.Where(o => o.Wait is not null).Select(o => o.Wait!.Value).OrderBy(w => w).ToList();
        row.WaitP50 = Math.Round(FleetRunWaits.Percentile(waits, 50), 3);
        row.WaitP90 = Math.Round(FleetRunWaits.Percentile(waits, 90), 3);
        row.WaitMax = waits.Count > 0 ? waits[^1] : 0;
    }

    /// <summary>Closes hours that can no longer gain a run, and drops hours past <see cref="Retention"/> or over <see cref="MaxRows"/>.</summary>
    public void Maintain(DateTimeOffset now)
    {
        lock (_gate) MaintainLocked(now);
    }

    private void MaintainLocked(DateTimeOffset now)
    {
        // An hour whose END is at or before the horizon can gain nothing more: every run in it is too old to count.
        var closeBefore = (now - AcceptWindow).ToUnixTimeMilliseconds() - 3_600_000;
        var dropBefore = (now - Retention).ToUnixTimeMilliseconds();
        foreach (var (key, row) in _rows.ToList())
        {
            if (row.Hour < dropBefore) { _rows.Remove(key); continue; }
            if (row.Open is not null && row.Hour <= closeBefore) row.Open = null;
        }
        if (_rows.Count > MaxRows)
            foreach (var (key, _) in _rows.OrderBy(kv => kv.Value.Hour).Take(_rows.Count - MaxRows).ToList()) _rows.Remove(key);
    }

    /// <summary>A copy of every hour, oldest first (what is saved, and what the stats read).</summary>
    public List<FleetRunHour> Rows()
    {
        lock (_gate) return _rows.Values.OrderBy(r => r.Hour).ThenBy(r => r.Machine, StringComparer.OrdinalIgnoreCase).Select(r => r.Copy()).ToList();
    }

    /// <summary>Replaces the history with saved hours (the daemon's start), then applies the bounds.</summary>
    public void Load(IEnumerable<FleetRunHour> rows, DateTimeOffset now)
    {
        lock (_gate)
        {
            _rows.Clear();
            foreach (var r in rows)
            {
                if (string.IsNullOrEmpty(r.Machine) || r.WaitHist.Length != FleetRunWaits.Buckets) continue;
                _rows[Key(r.Machine, r.Hour)] = r.Copy();
            }
            MaintainLocked(now);
        }
    }

    public int Count
    {
        get { lock (_gate) return _rows.Count; }
    }
}
