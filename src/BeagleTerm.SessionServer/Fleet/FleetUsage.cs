namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// What a machine had in use at one poll, from its <c>tman queue --json</c>, against its capacity: the host's use as tman
/// measured it (<c>measured</c>, tman 0.24+). An older tman says only what its queues have booked and the load it did not start
/// (<c>unattributed</c>), and the two are summed. That sum is no measure: a run using a tenth of its booking counts whole, and
/// read as one it drew a machine at 5.9 of 8 cores as 160% busy (2026-12-22). tman measures on Linux only; elsewhere
/// <see cref="Measured"/> is false and the sample is the bookings alone.
/// </summary>
/// <param name="Whole">What the whole physical machine uses, when this surface read it from its Windows sibling (<see cref="WholeOf"/>).</param>
internal readonly record struct FleetUsageSample(
    DateTimeOffset At, double Cores, long MemMb, double? CapacityCores, long? CapacityMemMb, bool Measured, TmanCost? Whole = null)
{
    /// <summary>
    /// The physical machine's use by Windows' own counters, which hold the WSL VM, as the WSL surface read them
    /// (<c>physical.peer.measured</c>); null when it read none that is fresh. A tman that
    /// could not measure publishes zeros beside its bookings, and no machine uses no memory.
    /// </summary>
    public static TmanCost? WholeOf(TmanQueueReport report) =>
        report.Physical?.Peer is { Reading: "fresh", Measured: { Os: "windows", HostCores: { } c, HostMemMb: { } m and > 0 } } ? new TmanCost(c, m) : null;

    /// <summary>
    /// The sample a queue report gives, or null when it says nothing usable. tman reports <c>unattributed</c>
    /// per queue as the host's load less THAT queue's admissions, so booked + unattributed of any one queue is
    /// the host's whole load (a booking that is idle counts at what it booked): the largest is taken, as
    /// the queue whose bookings are fullest.
    /// </summary>
    public static FleetUsageSample? From(DateTimeOffset at, TmanQueueReport report)
    {
        if (report.Queues.Count == 0) return null;
        var measured = report.Queues.Any(q => q.Unattributed is not null);
        double cores;
        long mem;
        // A host tman does not measure (Windows) reports zeros there, and no unattributed load: zeros are not a reading.
        if (measured && report.Queues.Select(q => q.Measured).FirstOrDefault(m => m is { BusyCores: not null, InUseMb: not null }) is { } real)
        {
            cores = real.BusyCores!.Value + (real.ReserveCores ?? 0);
            mem = real.InUseMb!.Value + (real.ReserveMb ?? 0);
        }
        else if (measured)
        {
            cores = report.Queues.Max(q => q.Booked.Cores + (q.Unattributed?.Cores ?? 0));
            mem = report.Queues.Max(q => q.Booked.MemMb + (q.Unattributed?.MemMb ?? 0));
        }
        else
        {
            cores = report.Queues.Sum(q => q.Booked.Cores);
            mem = report.Queues.Sum(q => q.Booked.MemMb);
        }
        return new FleetUsageSample(at, Math.Max(0, cores), Math.Max(0, mem), report.HostCores, report.HostMemMb, measured, WholeOf(report));
    }
}

/// <summary>One machine's or host's recent use, as the snapshot carries it (see <see cref="FleetUsageWire"/>).</summary>
internal sealed record FleetUsageSeriesWire(
    string Name, List<int?> Cpu, List<int?> Mem, int? CpuNow = null, int? MemNow = null, long? NowAt = null, bool? BookedOnly = null,
    bool? Partial = null);

/// <summary>
/// The fleet's recent use: per host and per machine, <c>cpu</c> and <c>mem</c> as whole percents of capacity
/// (above 100 when over it), one value per <see cref="Step"/> ms from <see cref="Start"/>, the PEAK of the
/// polls in that minute; null where no poll answered (nobody was looking, or the machine was down) — a gap,
/// never an invented value. <c>cpuNow</c>/<c>memNow</c> are the latest poll's.
/// </summary>
internal sealed record FleetUsageWire(long Start, int Step, List<FleetUsageSeriesWire> Hosts, List<FleetUsageSeriesWire> Machines);

/// <summary>
/// The daemon's record of what each machine had in use, a bounded ring per machine filled at every poll
/// that answered (<see cref="FleetMachinePoller.Polled"/>). The window cannot keep this — it would start
/// empty on every reload — so the aggregating daemon does, and the snapshot carries it per minute.
/// Polls come unevenly (5s locally, 15s remotely while someone looks, 5 minutes while nobody does): the
/// ring keeps them as they came, and <see cref="Wire"/> buckets them by minute, leaving empty minutes null.
/// </summary>
internal sealed class FleetUsageHistory
{
    internal static readonly TimeSpan Window = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan Step = TimeSpan.FromMinutes(1);
    internal const int Buckets = 30;
    /// <summary>Samples kept per machine: thirty minutes of the fastest poll (5s), whatever the rate.</summary>
    internal const int MaxSamples = 360;
    /// <summary>Machines remembered; an inventory far larger than this is not the dock's.</summary>
    internal const int MaxMachines = 128;
    /// <summary>A percent is shown up to this (a figure past it is a broken report, not a load).</summary>
    internal const int MaxPercent = 999;

    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedList<FleetUsageSample>> _rings = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Records a poll. Only one that answered counts: a stale or unreachable machine adds nothing, so its
    /// silence shows as a gap. A poll seen twice (same time) is recorded once. Returns whether it was recorded.
    /// </summary>
    public bool Record(string machine, MachinePoll poll)
    {
        if (poll.State != "ok" || poll.Queue is null || poll.PolledAt is not { } at) return false;
        if (FleetUsageSample.From(at, poll.Queue) is not { } sample) return false;
        lock (_gate)
        {
            if (!_rings.TryGetValue(machine, out var ring))
            {
                if (_rings.Count >= MaxMachines) Forget(at);
                if (_rings.Count >= MaxMachines) return false;
                _rings[machine] = ring = new LinkedList<FleetUsageSample>();
            }
            if (ring.Last is { } last && last.Value.At >= at) return false;
            ring.AddLast(sample);
            while (ring.Count > MaxSamples || (ring.First is { } first && at - first.Value.At > Window)) ring.RemoveFirst();
            return true;
        }
    }

    /// <summary>A copy of one machine's ring, oldest first (tests, and what <see cref="Wire"/> reads).</summary>
    public IReadOnlyList<FleetUsageSample> Samples(string machine)
    {
        lock (_gate) return _rings.TryGetValue(machine, out var ring) ? ring.ToList() : [];
    }

    // Under _gate: drops machines with nothing left in the window.
    private void Forget(DateTimeOffset now)
    {
        foreach (var (name, ring) in _rings.ToList())
            if (ring.Last is not { } last || now - last.Value.At > Window) _rings.Remove(name);
    }

    /// <summary>
    /// The snapshot's <c>usage</c>: thirty one-minute buckets ending with the one <paramref name="now"/> is in,
    /// for each machine of <paramref name="machines"/> and each host of <paramref name="hosts"/>. Null when no
    /// machine has a sample (an older or a fresh daemon, or a fleet without tman): the field is then absent.
    /// </summary>
    public FleetUsageWire? Wire(DateTimeOffset now, IReadOnlyList<FleetMachineWire> machines, IReadOnlyList<FleetHostWire> hosts)
    {
        var stepMs = (long)Step.TotalMilliseconds;
        var nowMs = now.ToUnixTimeMilliseconds();
        var start = nowMs - (nowMs % stepMs) - (Buckets - 1) * stepMs;

        var perMachine = new Dictionary<string, MachineSeries>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in machines)
        {
            var samples = Samples(m.Name);
            if (samples.Count == 0) continue;
            var series = MachineSeries.Of(samples, start, stepMs, m.Capacity?.Cores, m.Capacity?.MemMb);
            if (series.Latest is not null) perMachine[m.Name] = series;
        }
        if (perMachine.Count == 0) return null;

        var machineWires = machines.Where(m => perMachine.ContainsKey(m.Name))
            .Select(m => perMachine[m.Name].ToWire(m.Name)).ToList();

        var hostWires = new List<FleetUsageSeriesWire>();
        foreach (var h in hosts)
        {
            var surfaces = h.Surfaces.Where(perMachine.ContainsKey).Select(s => perMachine[s]).ToList();
            if (surfaces.Count == 0) continue;
            hostWires.Add(HostSeries(h, surfaces));
        }
        return new FleetUsageWire(start, (int)stepMs, hostWires, machineWires);
    }

    /// <summary>
    /// A host's series from its surfaces', per bucket: Windows' own counters for the whole machine where a surface read them
    /// (<see cref="FleetUsageSample.WholeOf"/>), else put together. A surface tman measured sees everything on the
    /// machine it measures — a Windows surface's measure would include its WSL VM — so the host's load is
    /// the LARGEST measured surface's, plus the bookings of the surfaces tman cannot measure (today a Windows
    /// surface, whose bookings run beside a measured WSL distro). A bucket no surface answered in stays null.
    /// </summary>
    private static FleetUsageSeriesWire HostSeries(FleetHostWire h, List<MachineSeries> surfaces)
    {
        double? capCores = h.Cores ?? surfaces.Max(s => s.CapCores);
        double? capMem = h.MemMb ?? surfaces.Max(s => s.CapMem);
        var cpu = new List<int?>(Buckets);
        var mem = new List<int?>(Buckets);
        for (var i = 0; i < Buckets; i++)
        {
            // A minute may hold polls with the whole reading and polls without: what one surface measured then is part of its peak.
            var (c, m) = surfaces.Any(s => s.WholeCores[i] is not null)
                ? (surfaces.Max(s => Largest(s.WholeCores[i], s.Measured ? s.Cores[i] : null)), surfaces.Max(s => Largest(s.WholeMem[i], s.Measured ? s.Mem[i] : null)))
                : Combine(surfaces.Select(s => (s.Cores[i], s.Mem[i], s.Measured)));
            cpu.Add(Percent(c, capCores));
            mem.Add(Percent(m, capMem));
        }
        var latest = surfaces.Where(s => s.Latest is not null).Select(s => s.Latest!.Value).ToList();
        var wholeAt = latest.Where(l => l.Whole is not null).OrderBy(l => l.At).Select(l => (FleetUsageSample?)l).LastOrDefault();
        var whole = wholeAt?.Whole;
        var (nc, nm) = whole is not null ? (whole.Cores, whole.MemMb)
            : Combine(latest.Select(l => ((double?)l.Cores, (double?)l.MemMb, l.Measured)));
        // Bookings alone on every surface, or on some (a Windows box beside its measured WSL distro): the
        // load nobody booked there — CI runners, browsers, a site's jobs — is not in the figure, and the
        // window must say so rather than show such a host as idler than it is.
        var allBooked = whole is null && surfaces.All(s => !s.Measured);
        var someBooked = whole is null && !allBooked && surfaces.Any(s => !s.Measured);
        return new FleetUsageSeriesWire(h.Name, cpu, mem,
            latest.Count > 0 ? Percent(nc, capCores) : null, latest.Count > 0 ? Percent(nm, capMem) : null,
            latest.Count > 0 ? (wholeAt?.At ?? latest.Max(l => l.At)).ToUnixTimeMilliseconds() : null, allBooked ? true : null, someBooked ? true : null);
    }

    private static double? Largest(double? a, double? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

    private static (double? Cores, double? Mem) Combine(IEnumerable<(double? Cores, double? Mem, bool Measured)> parts)
    {
        double? measuredCores = null, measuredMem = null, bookedCores = null, bookedMem = null;
        foreach (var (c, m, measured) in parts)
        {
            if (measured)
            {
                if (c is { } cc) measuredCores = Math.Max(measuredCores ?? 0, cc);
                if (m is { } mm) measuredMem = Math.Max(measuredMem ?? 0, mm);
            }
            else
            {
                if (c is { } cc) bookedCores = (bookedCores ?? 0) + cc;
                if (m is { } mm) bookedMem = (bookedMem ?? 0) + mm;
            }
        }
        double? Add(double? a, double? b) => a is null && b is null ? null : (a ?? 0) + (b ?? 0);
        return (Add(measuredCores, bookedCores), Add(measuredMem, bookedMem));
    }

    internal static int? Percent(double? used, double? capacity) =>
        used is { } u && capacity is { } c && c > 0 ? (int)Math.Clamp(Math.Round(u / c * 100, MidpointRounding.AwayFromZero), 0, MaxPercent) : null;

    /// <summary>One machine's samples, bucketed: the peak absolute use per bucket.</summary>
    private sealed class MachineSeries
    {
        public double?[] Cores { get; } = new double?[Buckets];
        public double?[] Mem { get; } = new double?[Buckets];
        public double?[] WholeCores { get; } = new double?[Buckets];
        public double?[] WholeMem { get; } = new double?[Buckets];
        public double? CapCores { get; private set; }
        public double? CapMem { get; private set; }
        public bool Measured { get; private set; }
        public FleetUsageSample? Latest { get; private set; }

        public static MachineSeries Of(IReadOnlyList<FleetUsageSample> samples, long start, long stepMs, double? capCores, long? capMem)
        {
            var s = new MachineSeries();
            foreach (var x in samples)
            {
                var i = (x.At.ToUnixTimeMilliseconds() - start) / stepMs;
                if (i < 0 || i >= Buckets) continue;
                s.Cores[i] = Math.Max(s.Cores[i] ?? 0, x.Cores);
                s.Mem[i] = Math.Max(s.Mem[i] ?? 0, x.MemMb);
                if (x.Whole is { } w)
                {
                    s.WholeCores[i] = Math.Max(s.WholeCores[i] ?? 0, w.Cores);
                    s.WholeMem[i] = Math.Max(s.WholeMem[i] ?? 0, w.MemMb);
                }
                s.Measured |= x.Measured;
                s.Latest = x;
                s.CapCores = x.CapacityCores ?? s.CapCores;
                s.CapMem = x.CapacityMemMb ?? s.CapMem;
            }
            // The capacity the snapshot shows wins over the one the sample carried.
            s.CapCores = capCores ?? s.CapCores;
            s.CapMem = capMem ?? s.CapMem;
            return s;
        }

        public FleetUsageSeriesWire ToWire(string name) => new(name,
            Cores.Select(c => Percent(c, CapCores)).ToList(),
            Mem.Select(m => Percent(m, CapMem)).ToList(),
            Latest is { } l ? Percent(l.Cores, CapCores) : null,
            Latest is { } l2 ? Percent(l2.MemMb, CapMem) : null,
            Latest?.At.ToUnixTimeMilliseconds(),
            Measured ? null : true);
    }
}
