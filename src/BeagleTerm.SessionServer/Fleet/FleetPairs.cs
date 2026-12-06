namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// What one surface measurably uses. <see cref="State"/> is <c>measured</c> (a reading from the latest poll),
/// <c>stale</c> (the last reading of a surface that has stopped answering, or a peer reading past
/// <see cref="FleetPairs.StaleAfter"/>), or <c>unknown</c> — no figures at all, with <see cref="Reason"/> and,
/// when there ever was a reading, <see cref="At"/> so the window can say how old it is. Unknown is never zero.
/// <para><see cref="Background"/> is the part tman did not book (services, the user's own work): tman's
/// measured use less every booking, or a Windows peer's <c>outside</c>. Null when tman gives no such figure.</para>
/// <para><see cref="Secondhand"/>: the reading is fresh but came the long way — the sibling could not be listed in
/// time, so tman read the <c>peer-load.json</c> the sibling writes into its store. <see cref="Detail"/> is tman's
/// explanation (<c>peer.error</c>). Not an error.</para>
/// </summary>
internal sealed record FleetMeasureWire(string State, double? Cores, long? MemMb, long? At, string? Source, string? Reason = null,
    FleetCostWire? Background = null, bool? Secondhand = null, string? Detail = null);

/// <summary>
/// One surface of a physical host that has several (a WSL distro and the Windows beside it): its share of
/// the host's combined cap (<see cref="Share"/> as a fraction, <see cref="ShareCap"/> in cores and MB when
/// the cap is known), what its queues have booked, what it measurably uses, what its CI runners book per
/// job (the inventory's <c>ci-runner</c> blocks), and <see cref="Over"/> — the resources whose measured use
/// exceeds the share. <see cref="PeerError"/> is this surface's tman failing to read its sibling's store,
/// which leaves it booking blind to the other side — only when tman says the peer is unreachable. A peer that
/// is reachable but carries an error was read secondhand (<c>peer-load.json</c>): that is <see cref="PeerNote"/>,
/// detail rather than a failure.
/// </summary>
internal sealed record FleetSideWire(
    string Machine, string Os, string Surface, string State,
    double Share, FleetCostWire? ShareCap, FleetCostWire Booked, FleetMeasureWire Measured,
    FleetCostWire? CiBooked = null, int? CiRunners = null, List<string>? Over = null, string? PeerError = null,
    string? PeerNote = null);

/// <summary>
/// How a physical host's capacity is split between its surfaces: the combined cap (tman's
/// <c>physical-host</c> when a surface reports one, else the inventory's <c>host-cores</c> /
/// <c>host-mem</c>, else the largest a surface sees — <see cref="CapSource"/> says which), the user
/// reserve taken off it once, and each side. <see cref="Imbalanced"/>: a side uses more than its share.
/// </summary>
internal sealed record FleetSplitWire(
    double? Cores, long? MemMb, string CapSource, FleetCostWire? UserReserve, List<FleetSideWire> Sides, bool Imbalanced);

/// <summary>
/// Builds a host's <see cref="FleetSplitWire"/> from its surfaces' polls — a pure function.
/// <para>
/// Each side is measured from what tman reports, never guessed. A Linux surface (a WSL distro included)
/// measures its own load: its queues' bookings plus <c>unattributed</c> (<see cref="FleetUsageSample"/>). A
/// Windows surface's tman does not measure itself today, so its load is read from its WSL sibling's report:
/// <c>physical.peer.outside</c> (the Windows host's load beyond its bookings and the VM, from Windows'
/// <c>host-load.json</c>) plus <c>physical.peer.booked</c>, as of <c>peer.loadAt</c>. tman leaves
/// <c>outside</c> null once that reading is two minutes old, and then the side is <c>unknown</c>, with the
/// reading's age. Should a Windows tman measure itself (its queues carrying <c>unattributed</c>), that wins:
/// its figures are the whole machine's, so the WSL side's measured cores and the VM's memory come off.
/// </para>
/// </summary>
internal static class FleetPairs
{
    /// <summary>A peer reading older than this is stale even if tman still reports it.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);

    public static FleetSplitWire? Split(IReadOnlyList<(FleetMachineSpec Spec, MachinePoll Poll)> members, FleetCostWire? userReserve,
        DateTimeOffset now)
    {
        if (members.Count < 2) return null;
        var physical = members.Select(m => m.Poll.Queue?.Physical).FirstOrDefault(p => p?.Cores is not null);
        double? cores;
        long? mem;
        string source;
        if (physical is not null)
        {
            (cores, mem, source) = (physical.Cores, physical.MemMb, "tman");
        }
        else if (members.FirstOrDefault(m => m.Spec.HostCores is not null).Spec is { } spec)
        {
            (cores, mem, source) = (spec.HostCores, spec.HostMemMb ?? members.Select(m => m.Spec.HostMemMb).FirstOrDefault(x => x is not null), "inventory");
        }
        else
        {
            cores = members.Max(m => m.Poll.Queue?.HostCores);
            mem = members.Max(m => m.Poll.Queue?.HostMemMb);
            source = "surfaces";
        }

        var shares = Shares(members);
        var sides = new List<FleetSideWire>();
        for (var i = 0; i < members.Count; i++)
        {
            var (s, poll) = members[i];
            var report = poll.Queue;
            FleetCostWire? shareCap = cores is { } c
                ? new FleetCostWire(Math.Max(0, (c - (userReserve?.Cores ?? 0)) * shares[i]),
                    mem is { } m ? (long)Math.Max(0, (m - (userReserve?.MemMb ?? 0)) * shares[i]) : 0)
                : null;
            var booked = report is null ? new FleetCostWire(0, 0)
                : new FleetCostWire(report.Queues.Sum(q => q.Booked.Cores), report.Queues.Sum(q => q.Booked.MemMb));
            var measured = Measure(s, poll, members, now);
            List<string>? over = null;
            if (shareCap is not null && measured.State != "unknown")
            {
                over = [];
                if (measured.Cores is { } mc && mc > shareCap.Cores) over.Add("cores");
                if (measured.MemMb is { } mm && mem is not null && mm > shareCap.MemMb) over.Add("mem");
                if (over.Count == 0) over = null;
            }
            FleetCostWire? ci = s.CiRunners.Count > 0
                ? new FleetCostWire(s.CiRunners.Sum(r => r.Cores ?? 0), s.CiRunners.Sum(r => r.MemMb ?? 0)) : null;
            var peer = report?.Physical?.Peer;
            // Unreachable is a failure; reachable with an error is tman reading the sibling's peer-load.json instead.
            var peerError = peer is { Reachable: false } ? peer.Error ?? "its sibling's tman store cannot be read" : null;
            var peerNote = peer is { Reachable: true, Error: { } note } ? note : null;
            sides.Add(new FleetSideWire(s.Name, s.Os, s.Surface, poll.State, shares[i], shareCap, booked, measured,
                ci, s.CiRunners.Count > 0 ? s.CiRunners.Count : null, over, peerError, peerNote));
        }
        return new FleetSplitWire(cores, mem, source, userReserve, sides, sides.Any(x => x.Over is not null));
    }

    /// <summary>
    /// Each side's fraction: the side's own tman <c>share</c>, else the inventory's <c>share</c>, else the rest
    /// of what the others claimed, split evenly.
    /// </summary>
    private static double[] Shares(IReadOnlyList<(FleetMachineSpec Spec, MachinePoll Poll)> members)
    {
        var shares = members.Select(m => m.Poll.Queue?.Physical?.Share ?? m.Spec.Share).ToArray();
        var claimed = shares.Where(x => x is not null).Sum(x => x!.Value);
        var open = shares.Count(x => x is null);
        var rest = open > 0 ? Math.Max(0, 1 - claimed) / open : 0;
        return shares.Select(x => x ?? rest).ToArray();
    }

    private static FleetMeasureWire Measure(FleetMachineSpec side, MachinePoll poll,
        IReadOnlyList<(FleetMachineSpec Spec, MachinePoll Poll)> members, DateTimeOffset now)
    {
        var at = poll.PolledAt?.ToUnixTimeMilliseconds();
        var answered = poll.State is "ok" or "stale" && poll.Queue is not null;
        var own = answered && poll.PolledAt is { } pa ? FleetUsageSample.From(pa, poll.Queue!) : null;
        var ownState = poll.State == "stale" ? "stale" : "measured";

        if (side.Os != "windows")
        {
            if (own is { Measured: true } o)
                return new FleetMeasureWire(ownState, o.Cores, o.MemMb, at, $"tman on {side.Name}", Background: Unbooked(o, poll.Queue!));
            return new FleetMeasureWire("unknown", null, null, at, null,
                answered ? "tman there does not measure the load it did not start" : poll.Error ?? StateText(poll.State));
        }

        // A Windows tman that measures itself: the whole machine's figures, less the WSL side's.
        var wsl = members.FirstOrDefault(m => !ReferenceEquals(m.Spec, side) && m.Spec.Os == "linux" && m.Spec.Surface == "wsl");
        if (poll.Queue?.Physical?.Measured is { } pm && answered && poll.PolledAt is { } pmAt)
            own = new FleetUsageSample(pmAt, pm.Cores, pm.MemMb, null, null, true);
        if (own is { Measured: true } w)
        {
            var wslSample = wsl.Spec is not null && wsl.Poll.Queue is { } wq && wsl.Poll.PolledAt is { } wat ? FleetUsageSample.From(wat, wq) : null;
            var vm = poll.Queue!.Physical?.Peer?.VmMemMb;
            var winCores = Math.Max(0, w.Cores - (wslSample is { Measured: true } ws ? ws.Cores : 0));
            var winMem = Math.Max(0, w.MemMb - (vm ?? 0));
            var winBooked = poll.Queue!.Queues.Sum(q => q.Booked.Cores);
            var winBookedMem = poll.Queue!.Queues.Sum(q => q.Booked.MemMb);
            return new FleetMeasureWire(ownState, winCores, winMem, at, $"tman on {side.Name}",
                Background: new FleetCostWire(Math.Max(0, winCores - winBooked), Math.Max(0, winMem - winBookedMem)));
        }

        // Else what its WSL sibling read of Windows' published host load.
        if (wsl.Spec is null)
            return new FleetMeasureWire("unknown", null, null, null, null, "no WSL surface beside it to read its host load");
        var peer = wsl.Poll.Queue?.Physical?.Peer;
        var loadAt = peer?.LoadAt;
        var loadMs = loadAt?.ToUnixTimeMilliseconds();
        var src = $"{wsl.Spec.Name}'s tman, from {side.Name}'s host-load reading";
        if (wsl.Poll.State is not ("ok" or "stale") || wsl.Poll.Queue is null)
            return new FleetMeasureWire("unknown", null, null, loadMs, null, $"{wsl.Spec.Name} is {StateText(wsl.Poll.State)}, and it reads this side's load");
        if (peer is null)
            return new FleetMeasureWire("unknown", null, null, null, null, $"{wsl.Spec.Name}'s tman reports no physical-host peer");
        // A newer tman says outright whether the reading counts; stale or missing is unknown, whatever else it reports.
        if (peer.Reading is "stale" or "missing")
            return new FleetMeasureWire("unknown", null, null, loadMs, null, peer.Reading == "missing"
                ? $"{side.Name} has never published a host-load reading" : $"{side.Name}'s last host-load reading is too old to count");
        if (peer.Outside is { } outside && loadAt is { } la)
        {
            var stale = wsl.Poll.State == "stale" || now - la > StaleAfter;
            var secondhand = peer is { Reachable: true, Error: not null };
            return new FleetMeasureWire(stale ? "stale" : "measured",
                outside.Cores + (peer.Booked?.Cores ?? 0), outside.MemMb + (peer.Booked?.MemMb ?? 0), loadMs,
                secondhand ? src + ", secondhand (peer-load.json)" : src,
                Background: new FleetCostWire(outside.Cores, outside.MemMb),
                Secondhand: secondhand ? true : null, Detail: secondhand ? peer.Error : null);
        }
        var reason = !peer.Reachable && peer.Error is not null ? peer.Error
            : loadAt is null ? $"{side.Name} has never published a host-load reading"
            : $"{side.Name}'s last host-load reading is too old to count";
        return new FleetMeasureWire("unknown", null, null, loadMs, null, reason);
    }

    /// <summary>What a surface measurably uses beyond everything its queues booked.</summary>
    private static FleetCostWire Unbooked(FleetUsageSample sample, TmanQueueReport report) =>
        new(Math.Max(0, sample.Cores - report.Queues.Sum(q => q.Booked.Cores)), Math.Max(0, sample.MemMb - report.Queues.Sum(q => q.Booked.MemMb)));

    private static string StateText(string state) => state switch
    {
        "no-tman" => "without tman",
        "unknown" => "not polled yet",
        _ => state,
    };
}
