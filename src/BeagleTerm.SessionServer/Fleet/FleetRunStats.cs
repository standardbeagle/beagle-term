using BeagleTerm.Utilities;
namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// One day of a host's (or the whole fleet's) work. Hours are summed into the day they started in, in the
/// daemon's time zone. <c>waitP50/P90Seconds</c> are merged from the hours' histograms (exact to a bucket,
/// interpolated inside it, never above <c>waitMaxSeconds</c>); null when no run queued that day.
/// <c>usedCores</c> is the CPU tman's runs used in that day over its hours so far, <c>utilisation</c> that over
/// <c>capacityCores</c> (0.25 = a quarter of the cores were busy with tman's runs, on average). It counts by when the CPU was used:
/// a run across midnight is shared between the days, and today holds the <c>underWayRuns</c>, which <c>runs</c> and <c>cpuHours</c>
/// count only once they end (<c>underWayUnmeasured</c> more are under way whose CPU tman cannot see). The fleet's are over the machines
/// that count that day (<see cref="FleetRunHostStatsWire"/>). <c>cancelled</c>
/// is runs that ended while still queued (moved, withdrawn, their caller gone): not in <c>runs</c>.
/// <para>
/// <b>Outcomes</b> (<see cref="RunOutcome"/>): a failing test is a <c>verdicts</c> count — the work's result and a
/// success for the fleet. Fleet health is <c>fleetFaults</c> = <c>infraFailures</c> (by <c>infraCauses</c>) +
/// <c>cancelledBySystem</c>, and <c>infraFailureRate</c> that over the classified runs (cancelled ones included).
/// Hours recorded before runs were classified cannot be split after the fact: their runs are <c>unclassifiedRuns</c>
/// and their generic failures (test failures among them) <c>unclassifiedFailures</c>, never re-labelled. <c>failures</c>
/// is the two together, for older readers. <c>bookedOverUsedCores</c> is booked core-hours over cpu-hours, and
/// <c>bookedOverPeakMem</c> booked memory over peak memory (wall-weighted, runs reporting both): how far bookings
/// overstate use (1 = exact). Both are over the runs tman could measure: <c>unmeasuredCoreHours</c> of the booked hours, in
/// <c>unmeasuredRuns</c> runs, are for work it could not see (a Windows job booked from WSL), whose CPU is not in
/// <c>cpuHours</c> or <c>utilisation</c> either. <c>otherMayBeHolds</c> is the <c>other</c> runs of hours counted while a container's
/// standing hold still counted as one: up to that many of <c>runs</c> are not work.
/// </para>
/// </summary>
internal sealed record FleetRunDayWire(
    string Date, int Runs, Dictionary<string, int> Kinds, int Failures, int Cancelled,
    double CpuHours, double WallHours, double BookedCoreHours,
    int Waited, double? WaitP50Seconds, double? WaitP90Seconds, double? WaitMaxSeconds,
    double? CapacityCores, double? UsedCores, double? Utilisation,
    int Passed = 0, int Verdicts = 0, int InfraFailures = 0, Dictionary<string, int>? InfraCauses = null,
    int CancelledByOwner = 0, int CancelledBySystem = 0, int Relocated = 0, int Unknown = 0,
    int FleetFaults = 0, double? InfraFailureRate = null, int UnclassifiedRuns = 0, int UnclassifiedFailures = 0,
    double? BookedOverUsedCores = null, double? BookedOverPeakMem = null,
    double UnmeasuredCoreHours = 0, int UnmeasuredRuns = 0, int OtherMayBeHolds = 0,
    int UnderWayRuns = 0, int UnderWayUnmeasured = 0);

/// <summary>
/// One physical machine, or the fleet. <c>busy</c> is the whole machine now, beside the days, which know only tman's runs.
/// <c>leftOut</c> is why its cores and its use are not in the fleet's share: it may take no work (on any day), or does not answer or
/// has left the inventory (today). Its runs are counted all the same.
/// </summary>
internal sealed record FleetRunHostStatsWire(string Host, List<string> Machines, double? CapacityCores, List<FleetRunDayWire> Days, FleetRunDayWire Total,
    FleetBusyWire? Busy = null, string? LeftOut = null);

/// <summary>
/// "Are we getting more efficient at taking on work?" — the recent complete days against the ones before:
/// runs and cpu-hours per day, and the p90 queue wait. <c>verdict</c>: <c>more-efficient</c> (more work without clearly
/// longer waits, or the same work at clearly shorter ones), <c>less-efficient</c> (clearly longer waits without more
/// work), <c>mixed</c> (more work but longer waits, or less work and shorter), <c>steady</c> (no more work, waits about
/// the same), <c>not-comparable</c> (the verdict hangs on hours that may count containers' holds as runs), or
/// <c>not-enough-data</c> (fewer than two complete days with runs on either side). "Clearly" is over 10% and 30 s.
/// </summary>
internal sealed record FleetRunTrendWire(
    string Verdict, int WindowDays,
    double? RunsPerDayBefore, double? RunsPerDayRecent,
    double? CpuHoursPerDayBefore, double? CpuHoursPerDayRecent,
    double? WaitP90Before, double? WaitP90Recent);

/// <summary>When each machine's tman records were last read, why the last read failed if it did, and whether its latest work may be missing (<c>behind</c>).</summary>
internal sealed record FleetRunCollectionWire(string Machine, long? CollectedAt, long? AttemptedAt, string? Error, int Counted, bool? Behind = null);

internal sealed record FleetRunStatsWire(
    int Days, string From, string To, string TimeZone, long At,
    List<FleetRunHostStatsWire> Hosts, FleetRunHostStatsWire Fleet, FleetRunTrendWire Trend,
    List<FleetRunCollectionWire> Collection, int StoredHours, int RetentionDays);

/// <summary>
/// The efficiency view (<c>fleet.stats</c>; <c>bctl fleet stats</c>; the Fleet panel's chart): the run
/// history summed per host per day, the fleet's total, and the trend. A pure function of the stored hours —
/// the panel and the CLI only render what it returns.
/// </summary>
internal static class FleetRunStats
{
    internal const int MaxDays = 400;
    internal const int DefaultDays = 14;

    public static int ClampDays(int? days) => Math.Clamp(days ?? DefaultDays, 1, MaxDays);

    public static FleetRunStatsWire Build(IReadOnlyList<FleetRunHour> rows, int days, DateTimeOffset now, TimeZoneInfo zone,
        IReadOnlyList<FleetRunCollectionWire>? collection = null, IReadOnlyList<FleetHostNow>? hostsNow = null)
    {
        days = ClampDays(days);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var first = today.AddDays(-(days - 1));
        DateOnly DayOf(long hourMs) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(hourMs), zone).DateTime);
        var dates = Enumerable.Range(0, days).Select(i => first.AddDays(i)).ToList();

        // Each host's cores: the largest any of its machines reported (a Windows box and its WSL distro share them),
        // on that day, else the latest known — an idle day still had the cores available. A machine that ran nothing had them too.
        var rowsOf = rows.ToLookup(r => r.Host, StringComparer.OrdinalIgnoreCase);
        var nowOf = (hostsNow ?? []).ToDictionary(h => h.Host, StringComparer.OrdinalIgnoreCase);
        var names = rowsOf.Select(g => g.Key).Concat(nowOf.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        var hosts = new List<FleetRunHostStatsWire>();
        var fleetDays = dates.ToDictionary(d => d, _ => new Acc());
        foreach (var name in names)
        {
            var g = rowsOf[name].ToList();
            var host = nowOf.GetValueOrDefault(name);
            // The machine's own cores: a WSL distro may be given fewer than its machine has.
            var latestCap = host?.Cores ?? g.Where(r => r.CapacityCores is not null).OrderBy(r => r.Hour).Select(r => r.CapacityCores).LastOrDefault();
            var leftOutToday = host is not null ? host.TakesNoWork ?? host.NoAnswer : hostsNow is null ? null : "no longer in the machine inventory";
            var perDay = dates.ToDictionary(d => d, _ => new Acc());
            foreach (var r in g)
            {
                var d = DayOf(r.Hour);
                if (perDay.TryGetValue(d, out var acc)) acc.Add(r);
                foreach (var (hour, cpu) in r.CpuBefore ?? [])
                    if (perDay.TryGetValue(DayOf(hour), out var earlier)) earlier.Used = earlier.Used + cpu;
            }
            if (host is not null) perDay[today].AddUnderWay(host.UnderWay, g, MidnightOf(today, zone));
            var dayWires = new List<FleetRunDayWire>();
            var total = new Acc();
            foreach (var d in dates)
            {
                var acc = perDay[d];
                acc.Capacity = acc.Capacity is { } seen && latestCap is { } cap ? Math.Max(seen, cap) : acc.Capacity ?? latestCap;
                var hours = HoursOf(d, today, now, zone);
                acc.CoreHours = (acc.Capacity ?? 0) * hours;
                dayWires.Add(acc.Wire(d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), hours));
                total.Merge(acc);
                total.MergeUse(acc);
                total.AvailableHours = total.AvailableHours + hours;
                fleetDays[d].Merge(acc);
                if ((d == today ? leftOutToday : host?.TakesNoWork) is not null) continue;
                fleetDays[d].MergeUse(acc);
                fleetDays[d].SumCapacity(acc.Capacity);
            }
            total.Capacity = latestCap;
            hosts.Add(new FleetRunHostStatsWire(name,
                g.Select(r => r.Machine).Concat(host?.Machines ?? []).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList(),
                latestCap, dayWires, total.Wire("total", total.AvailableHours), host?.Busy, leftOutToday));
        }

        var fleetDayWires = new List<FleetRunDayWire>();
        var fleetTotal = new Acc();
        var fleetCap = fleetDays[today].CapacitySum;
        foreach (var d in dates)
        {
            var acc = fleetDays[d];
            acc.Capacity = acc.CapacitySum;
            var hours = HoursOf(d, today, now, zone);
            fleetDayWires.Add(acc.Wire(d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), hours));
            fleetTotal.Merge(acc);
            fleetTotal.MergeUse(acc);
            fleetTotal.AvailableHours = fleetTotal.AvailableHours + hours;
        }
        fleetTotal.Capacity = fleetCap;
        var fleet = new FleetRunHostStatsWire("fleet", hosts.SelectMany(h => h.Machines).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            fleetCap, fleetDayWires, fleetTotal.Wire("total", fleetTotal.AvailableHours), hostsNow is null ? null : BusyNow(hosts));

        var trend = Trend(dates.Where(d => d < today).Select(d => fleetDays[d]).ToList());
        return new FleetRunStatsWire(days, first.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), zone.Id, now.ToUnixTimeMilliseconds(),
            hosts, fleet, trend, collection?.ToList() ?? [], rows.Count, (int)FleetRunHistory.Retention.TotalDays);
    }

    /// <summary>The machines that count, together: those measured, with the others named.</summary>
    private static FleetBusyWire BusyNow(IReadOnlyList<FleetRunHostStatsWire> hosts)
    {
        var counted = hosts.Where(h => h.LeftOut is null && h.Busy is not null).ToList();
        if (counted.Count == 0) return FleetBusyWire.Unknown("no machine that may take work answers");
        var measured = counted.Select(h => h.Busy!).Where(b => b.State == "measured").ToList();
        var missing = counted.Where(h => h.Busy!.State != "measured").Select(h => $"{h.Host} ({h.Busy!.Reason})").ToList();
        var reason = missing.Count > 0 ? string.Join("; ", missing) : null;
        return measured.Count == 0 ? FleetBusyWire.Unknown(reason!)
            : FleetBusyWire.Measured(measured.Sum(b => b.Cores!.Value), measured.Sum(b => b.CapacityCores!.Value), measured.Min(b => b.At), reason);
    }

    private static DateTimeOffset MidnightOf(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue);
        if (zone.IsInvalidTime(local)) local = local.AddHours(1); // the hour the clocks skip
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    // The hours of a day that have passed: all of a past day, today's so far (at least a minute).
    private static double HoursOf(DateOnly d, DateOnly today, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (d < today) return 24;
        var local = TimeZoneInfo.ConvertTime(now, zone);
        return Math.Max(local.TimeOfDay.TotalHours, 1.0 / 60);
    }

    /// <summary>The trend over complete days, oldest first: the later half against the earlier.</summary>
    internal static FleetRunTrendWire Trend(IReadOnlyList<Acc> complete)
    {
        var half = complete.Count / 2;
        var before = complete.Take(half).ToList();
        var recent = complete.Skip(complete.Count - half).ToList();
        if (half < 2 || before.Count(a => a.Runs > 0) < 2 || recent.Count(a => a.Runs > 0) < 2)
            return new FleetRunTrendWire("not-enough-data", half, null, null, null, null, null, null);
        Acc Sum(List<Acc> part) { var s = new Acc(); foreach (var a in part) s.Merge(a); return s; }
        var b = Sum(before);
        var r = Sum(recent);
        var (runsB, p90B) = Load(b, half, withoutHolds: false);
        var (runsR, p90R) = Load(r, half, withoutHolds: false);
        var verdict = Judge(runsB, p90B, runsR, p90R);
        // Older hours may count containers' holds as runs that never waited; how many is not known. The verdict stands
        // only when it is the same whether none or all of them were holds, on either side.
        foreach (var (cleanB, cleanR) in new[] { (true, false), (false, true), (true, true) })
        {
            var (rb, pb) = Load(b, half, cleanB);
            var (rr, pr) = Load(r, half, cleanR);
            if (Judge(rb, pb, rr, pr) != verdict) { verdict = "not-comparable"; break; }
        }
        return new FleetRunTrendWire(verdict, half, R(runsB), R(runsR), R(b.Cpu / 3600 / half), R(r.Cpu / 3600 / half), R(p90B), R(p90R));
    }

    /// <summary>Runs a day and the p90 wait of one side; <paramref name="withoutHolds"/> takes out every run that may be a container's hold.</summary>
    private static (double Runs, double P90) Load(Acc a, int days, bool withoutHolds)
    {
        // A hold never waited, so a run that did is none.
        var holds = withoutHolds ? Math.Min(a.OtherMayBeHolds, a.Hist[0] + Math.Max(0, a.Runs - a.Waited)) : 0;
        var hist = (int[])a.Hist.Clone();
        hist[0] = Math.Max(0, hist[0] - holds);
        return ((double)(a.Runs - holds) / days, FleetRunWaits.Percentile(hist, 90, a.WaitMax));
    }

    private static string Judge(double runsB, double p90B, double runsR, double p90R)
    {
        var more = runsR > runsB * 1.05;
        var less = runsR < runsB * 0.95;
        var margin = Math.Max(30, p90B * 0.10);
        var waitUp = p90R > p90B + margin;
        var waitDown = p90R < p90B - margin;
        return (more, less, waitUp, waitDown) switch
        {
            (true, _, false, _) => "more-efficient",
            (false, false, _, true) => "more-efficient",
            (_, true, true, _) => "less-efficient",
            (true, _, true, _) or (_, true, _, true) => "mixed",
            (false, false, true, _) => "less-efficient",
            _ => "steady",
        };
    }

    private static double R(double v) => Math.Round(v, 2);

    /// <summary>A sum of hours (or of days).</summary>
    internal sealed class Acc
    {
        public int Runs, Failures, Cancelled, Waited;
        public int Passed, Verdicts, Infra, ByOwner, BySystem, Relocated, Unknown, ClassifiedCount, UnclassifiedRuns, UnclassifiedFailures;
        public readonly Dictionary<string, int> Causes = new(StringComparer.Ordinal);
        public int UnmeasuredRuns, OtherMayBeHolds;
        public double Cpu, Wall, Booked, Unmeasured, WaitMax, BookedMem, PeakMem;
        public readonly int[] Hist = new int[FleetRunWaits.Buckets];
        public readonly Dictionary<string, int> Kinds = new(StringComparer.Ordinal);
        public double? Capacity;
        public double? CapacitySum;
        public double AvailableHours;
        // CPU seconds by when they were used (Cpu is by when the run ended), of the core-hours there were.
        public double Used, CoreHours;
        public int UnderWay, UnderWayUnmeasured;

        public void Add(FleetRunHour r)
        {
            Runs += r.Runs;
            Failures += r.Failures;
            Cancelled += r.Cancelled;
            Waited += r.Waited;
            Cpu += r.CpuSeconds;
            Used += r.CpuSeconds - (r.CpuBefore?.Values.Sum() ?? 0);
            Wall += r.WallSeconds;
            Booked += r.BookedCoreSeconds;
            Unmeasured += r.UnmeasuredCoreSeconds;
            UnmeasuredRuns += r.UnmeasuredRuns;
            if (!r.HoldsLeftOut) OtherMayBeHolds += r.Kinds.GetValueOrDefault("other");
            BookedMem += r.BookedMemMbSeconds;
            PeakMem += r.PeakMemMbSeconds;
            if (r.OutcomeVersion >= 1)
            {
                Passed += r.Passed;
                Verdicts += r.Verdicts;
                Infra += r.InfraFailures;
                ByOwner += r.CancelledByOwner;
                BySystem += r.CancelledBySystem;
                Relocated += r.Relocated;
                Unknown += r.Unknown;
                ClassifiedCount += r.Runs + r.Cancelled;
                foreach (var (k, n) in r.InfraCauses) Causes[k] = Causes.GetValueOrDefault(k) + n;
            }
            else
            {
                UnclassifiedRuns += r.Runs;
                UnclassifiedFailures += r.Failures;
            }
            WaitMax = Math.Max(WaitMax, r.WaitMax);
            for (var i = 0; i < Hist.Length && i < r.WaitHist.Length; i++) Hist[i] += r.WaitHist[i];
            foreach (var (k, n) in r.Kinds) Kinds[k] = Kinds.GetValueOrDefault(k) + n;
            if (r.CapacityCores is { } c) Capacity = Math.Max(Capacity ?? 0, c);
        }

        public void Merge(Acc a)
        {
            Runs += a.Runs;
            Failures += a.Failures;
            Cancelled += a.Cancelled;
            Waited += a.Waited;
            Cpu += a.Cpu;
            Wall += a.Wall;
            Booked += a.Booked;
            Unmeasured += a.Unmeasured;
            UnmeasuredRuns += a.UnmeasuredRuns;
            OtherMayBeHolds += a.OtherMayBeHolds;
            BookedMem += a.BookedMem;
            PeakMem += a.PeakMem;
            Passed += a.Passed;
            Verdicts += a.Verdicts;
            Infra += a.Infra;
            ByOwner += a.ByOwner;
            BySystem += a.BySystem;
            Relocated += a.Relocated;
            Unknown += a.Unknown;
            ClassifiedCount += a.ClassifiedCount;
            UnclassifiedRuns += a.UnclassifiedRuns;
            UnclassifiedFailures += a.UnclassifiedFailures;
            foreach (var (k, n) in a.Causes) Causes[k] = Causes.GetValueOrDefault(k) + n;
            WaitMax = Math.Max(WaitMax, a.WaitMax);
            for (var i = 0; i < Hist.Length; i++) Hist[i] += a.Hist[i];
            foreach (var (k, n) in a.Kinds) Kinds[k] = Kinds.GetValueOrDefault(k) + n;
        }

        /// <summary>Today's runs that have not ended. One that ended after the poll and is in the history already is not counted again.</summary>
        public void AddUnderWay(IReadOnlyList<FleetRunUnderWay> runs, IReadOnlyList<FleetRunHour> rows, DateTimeOffset midnight)
        {
            if (runs.Count == 0) return;
            var ended = rows.SelectMany(r => (r.Open ?? []).Select(o => (r.Machine.ToLowerInvariant(), o.Id))).ToHashSet();
            foreach (var run in runs)
            {
                if (ended.Contains((run.Machine.ToLowerInvariant(), run.Id))) continue;
                if (run.CpuSeconds is null) { UnderWayUnmeasured++; continue; }
                UnderWay++;
                Used += run.UsedSince(midnight);
            }
        }

        /// <summary>The use and the core-hours it is a share of: apart from <see cref="Merge"/>, since the fleet leaves out machines that take no work.</summary>
        public void MergeUse(Acc a)
        {
            Used += a.Used;
            CoreHours += a.CoreHours;
            UnderWay += a.UnderWay;
            UnderWayUnmeasured += a.UnderWayUnmeasured;
        }

        public void SumCapacity(double? c)
        {
            if (c is { } v) CapacitySum = (CapacitySum ?? 0) + v;
        }

        public FleetRunDayWire Wire(string date, double hours)
        {
            double? used = hours > 0 ? R(Used / 3600 / hours) : null;
            double? util = CoreHours > 0 ? Math.Round(Used / 3600 / CoreHours, 4) : null;
            return new FleetRunDayWire(date, Runs, new Dictionary<string, int>(Kinds, StringComparer.Ordinal), Failures, Cancelled,
                R(Cpu / 3600), R(Wall / 3600), R(Booked / 3600), Waited,
                Waited > 0 ? R(FleetRunWaits.Percentile(Hist, 50, WaitMax)) : null,
                Waited > 0 ? R(FleetRunWaits.Percentile(Hist, 90, WaitMax)) : null,
                Waited > 0 ? R(WaitMax) : null,
                Capacity, used, util,
                Passed, Verdicts, Infra, new Dictionary<string, int>(Causes, StringComparer.Ordinal),
                ByOwner, BySystem, Relocated, Unknown,
                Infra + BySystem, ClassifiedCount > 0 ? Math.Round((double)(Infra + BySystem) / ClassifiedCount, 4) : null,
                UnclassifiedRuns, UnclassifiedFailures,
                Cpu > 0 ? R(Math.Max(0, Booked - Unmeasured) / Cpu) : null,
                PeakMem > 0 ? R(BookedMem / PeakMem) : null,
                R(Unmeasured / 3600), UnmeasuredRuns, OtherMayBeHolds, UnderWay, UnderWayUnmeasured);
        }
    }
}
