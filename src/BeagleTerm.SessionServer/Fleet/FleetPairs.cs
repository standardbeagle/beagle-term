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
    double? Cores, long? MemMb, string CapSource, FleetCostWire? UserReserve, List<FleetSideWire> Sides, bool Imbalanced,
    FleetTotalWire? Total = null);

/// <summary>
/// What the whole physical machine measurably uses. <c>measured</c> (or <c>stale</c>): a system-wide reading —
/// a Windows side's own counters, which include the WSL VM — else every side's figure, summed (a Windows side
/// read from its sibling is Windows without the VM, and the WSL side is the VM's inside, so the sum is the
/// machine). <c>partial</c>: some side is unknown, so this is the sum of what is known and
/// <see cref="Missing"/> names the rest — a floor, never the machine. <c>unknown</c>: nothing is known.
/// </summary>
internal sealed record FleetTotalWire(string State, double? Cores, long? MemMb, long? At, string Source, List<string>? Missing = null);

/// <summary>
/// Builds a host's <see cref="FleetSplitWire"/> from its surfaces' polls — a pure function.
/// <para>
/// Each side is measured from what tman reports, never guessed. A Linux surface (a WSL distro included)
/// measures its own load (<see cref="FleetUsageSample"/>). A
/// Windows surface's tman does not measure itself today, so its load is read from its WSL sibling's report: Windows' counters for
/// the whole machine less the WSL sides' use (<see cref="FleetUsageSample.WholeOf"/>); from an older tman,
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

    /// <summary>The physical machine's cores: as tman or the inventory gives them, else the most any of its sides reports.</summary>
    internal static double? CoresOf(IReadOnlyList<(FleetMachineSpec Spec, MachinePoll Poll)> members) =>
        members.Select(m => m.Poll.Queue?.Physical?.Cores).FirstOrDefault(c => c is not null)
        ?? members.Select(m => m.Spec.HostCores).FirstOrDefault(c => c is not null)
        ?? members.Max(m => m.Poll.Queue?.HostCores);

    /// <summary>What the whole machine uses, whether it has two sides or is one surface alone.</summary>
    internal static FleetTotalWire WholeMachine(IReadOnlyList<(FleetMachineSpec Spec, MachinePoll Poll)> members, DateTimeOffset now)
    {
        if (Split(members, null, now)?.Total is { } total) return total;
        var only = Measure(members[0].Spec, members[0].Poll, members, now);
        return new FleetTotalWire(only.State, only.Cores, only.MemMb, only.At, only.Reason ?? only.Source ?? "");
    }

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
            var booked = BookedHere(i, members);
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
        return new FleetSplitWire(cores, mem, source, userReserve, sides, sides.Any(x => x.Over is not null), Total(members, sides, now));
    }

    /// <summary>
    /// What a surface's queue has admitted for work that runs on its sibling (label <c>on=peer</c>: a WSL queue's hold for a Windows
    /// CI job or E2E run). It is booked there because that queue is the machine's one line, and it is the sibling's load.
    /// </summary>
    internal static FleetCostWire? ForPeer(TmanQueue queue)
    {
        var peers = queue.Entries.Where(e => e.State is "running" or "held" && e.Labels.GetValueOrDefault("on") == "peer").ToList();
        return peers.Count == 0 ? null : new FleetCostWire(peers.Sum(e => e.Cores ?? 0), peers.Sum(e => e.MemMb ?? 0));
    }

    /// <summary>What the siblings of <paramref name="side"/> have booked for work that runs on it; null when nothing.</summary>
    internal static FleetCostWire? FromPeers(int side, IReadOnlyList<(FleetMachineSpec Spec, MachinePoll Poll)> members)
    {
        // A queue's peer is the first surface of the host under the other OS: Windows for a distro's, the distro for Windows'.
        int PeerOf(int i) => Enumerable.Range(0, members.Count).FirstOrDefault(j => members[j].Spec.Os != members[i].Spec.Os, -1);
        var by = Enumerable.Range(0, members.Count).Where(i => PeerOf(i) == side)
            .SelectMany(i => members[i].Poll.Queue?.Queues ?? []).Select(ForPeer).Where(c => c is not null).ToList();
        return by.Count == 0 ? null : new FleetCostWire(by.Sum(c => c!.Cores), by.Sum(c => c!.MemMb));
    }

    /// <summary>What is booked for work that runs on this side, whichever side's queue holds the booking.</summary>
    private static FleetCostWire BookedHere(int side, IReadOnlyList<(FleetMachineSpec Spec, MachinePoll Poll)> members)
    {
        var queues = members[side].Poll.Queue?.Queues ?? [];
        var away = members.All(m => m.Spec.Os == members[side].Spec.Os) ? [] : queues.Select(ForPeer).Where(c => c is not null).ToList();
        var from = FromPeers(side, members);
        return new FleetCostWire(Math.Round(queues.Sum(q => q.Booked.Cores) - away.Sum(c => c!.Cores) + (from?.Cores ?? 0), 2),
            queues.Sum(q => q.Booked.MemMb) - away.Sum(c => c!.MemMb) + (from?.MemMb ?? 0));
    }

    /// <summary>The machine's total: a system-wide Windows reading when there is one, else the sides summed (<see cref="FleetTotalWire"/>).</summary>
    internal static FleetTotalWire Total(IReadOnlyList<(FleetMachineSpec Spec, MachinePoll Poll)> members, IReadOnlyList<FleetSideWire> sides, DateTimeOffset now)
    {
        foreach (var (spec, poll) in members)
        {
            if (spec.Os != "windows" || SystemWide(poll) is not { } w) continue;
            return new FleetTotalWire(poll.State == "stale" ? "stale" : "measured", Math.Round(w.Cores, 2), w.MemMb,
                w.At.ToUnixTimeMilliseconds(), $"{spec.Name}'s system-wide counters (WSL VM included)");
        }
        // The same counters, as the WSL side read them.
        foreach (var (spec, poll) in members)
        {
            if (poll.State is not ("ok" or "stale") || poll.Queue is not { } q || FleetUsageSample.WholeOf(q) is not { } whole) continue;
            var windows = members.FirstOrDefault(m => m.Spec.Os == "windows").Spec?.Name ?? "Windows";
            var readAt = q.Physical!.Peer!.LoadAt ?? poll.PolledAt;
            return new FleetTotalWire(poll.State == "stale" || now - readAt > StaleAfter ? "stale" : "measured", Math.Round(whole.Cores, 2), whole.MemMb,
                readAt?.ToUnixTimeMilliseconds(), $"{windows}'s system-wide counters (WSL VM included), read by {spec.Name}");
        }
        var known = sides.Where(x => x.Measured.State != "unknown").ToList();
        var missing = sides.Where(x => x.Measured.State == "unknown").Select(x => x.Machine).ToList();
        if (known.Count == 0)
            return new FleetTotalWire("unknown", null, null, null, "no side of it could be measured", missing);
        var cores = known.All(x => x.Measured.Cores is not null) ? Math.Round(known.Sum(x => x.Measured.Cores!.Value), 2) : (double?)null;
        var mem = known.All(x => x.Measured.MemMb is not null) ? known.Sum(x => x.Measured.MemMb!.Value) : (long?)null;
        var at = known.Select(x => x.Measured.At).Where(a => a is not null).DefaultIfEmpty(null).Min();
        var state = missing.Count > 0 ? "partial" : known.Any(x => x.Measured.State == "stale") ? "stale" : "measured";
        return new FleetTotalWire(state, cores, mem, at, missing.Count > 0
            ? $"the sum of {string.Join(", ", known.Select(x => x.Machine))}; {string.Join(", ", missing)} unknown"
            : $"the sum of {string.Join(", ", known.Select(x => x.Machine))}", missing.Count > 0 ? missing : null);
    }

    /// <summary>A Windows tman's reading of its whole machine (WSL VM included), when it measures itself.</summary>
    private static FleetUsageSample? SystemWide(MachinePoll poll)
    {
        if (poll.State is not ("ok" or "stale") || poll.Queue is not { } q || poll.PolledAt is not { } at) return null;
        if (q.Physical?.Measured is { } pm) return new FleetUsageSample(at, pm.Cores, pm.MemMb, null, null, true);
        return FleetUsageSample.From(at, q) is { Measured: true } own ? own : null;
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
        // When there was last a reading: a poll that got none is no reading, and its time would say "read 5s ago" of a machine that is gone.
        var at = (poll.State is "ok" or "stale" or "no-tman" ? poll.PolledAt : poll.AnsweredAt)?.ToUnixTimeMilliseconds();
        // Off with its host in the other mode: it uses nothing, which is known.
        if (poll.State == "asleep") return new FleetMeasureWire("measured", 0, 0, at, "off: " + poll.Error);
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
        // Windows' own counters for the whole machine, less what the WSL sides use of it. (`outside` leaves out what the WSL queue
        // booked for work on this side, so a Windows box running only its CI jobs read as using nothing.)
        if (FleetUsageSample.WholeOf(wsl.Poll.Queue) is { } whole && loadAt is { } wholeAt)
        {
            var distros = members.Where(m => m.Spec.Os != "windows" && m.Poll is { State: "ok" or "stale", Queue: not null, PolledAt: not null })
                .Select(m => FleetUsageSample.From(m.Poll.PolledAt!.Value, m.Poll.Queue!)).Where(x => x is { Measured: true }).ToList();
            var vm = poll.Queue?.Physical?.Peer?.VmMemMb ?? distros.Sum(d => d!.Value.MemMb);
            var useCores = Math.Max(0, whole.Cores - distros.Sum(d => d!.Value.Cores));
            var useMem = Math.Max(0, whole.MemMb - vm);
            var mine = BookedHere(members.ToList().FindIndex(m => ReferenceEquals(m.Spec, side)), members);
            var relayed = peer is { Reachable: true, Error: not null };
            return new FleetMeasureWire(wsl.Poll.State == "stale" || now - wholeAt > StaleAfter ? "stale" : "measured", useCores, useMem, loadMs,
                relayed ? src + ", secondhand (peer-load.json)" : src,
                Background: new FleetCostWire(Math.Max(0, useCores - mine.Cores), Math.Max(0, useMem - mine.MemMb)),
                Secondhand: relayed ? true : null, Detail: relayed ? peer.Error : null);
        }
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
    internal static FleetCostWire Unbooked(FleetUsageSample sample, TmanQueueReport report) =>
        new(Math.Max(0, sample.Cores - report.Queues.Sum(q => q.Booked.Cores)), Math.Max(0, sample.MemMb - report.Queues.Sum(q => q.Booked.MemMb)));

    private static string StateText(string state) => state switch
    {
        "no-tman" => "without tman",
        "unknown" => "not polled yet",
        _ => state,
    };
}
