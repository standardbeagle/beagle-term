namespace BeagleTerm.SessionServer.Fleet;

// ---- the snapshot's wire shape (docs/features/fleet-allocation.md; camelCase, nulls omitted) ------

internal sealed record FleetCostWire(double Cores, long MemMb, int? Slots = null);

/// <summary>
/// One tman queue. <see cref="Budget"/> is tman's EFFECTIVE budget (declared ∩ capacity − user reserve −
/// the peer surface's share; tman reports that as <c>budget</c> and the config's as <c>declaredBudget</c>),
/// which is what the panel draws. <see cref="Unattributed"/> is machine-wide, repeated on every queue.
/// </summary>
internal sealed record FleetQueueWire(
    string Name, FleetCostWire Budget, FleetCostWire Booked, FleetCostWire Free, FleetCostWire? Unattributed,
    bool ExclusiveHeld, int AdmittedCount, int WaitingCount,
    // What the machine really has, the part that holds still (tman 0.24's measured): the trust mode and the guard's reason
    // it is closed. Its free / in-use / to-come figures move on every poll, and what bumps the snapshot's rev must not.
    FleetQueueMeasuredWire? Measured = null,
    // The part of Booked for work that runs on the machine's other surface (FleetPairs.ForPeer); absent when none.
    FleetCostWire? ForPeer = null);

internal sealed record FleetQueueMeasuredWire(string? Mode, string? Closed,
    // The over-use check's inputs, not the panel's: they move every poll.
    [property: System.Text.Json.Serialization.JsonIgnore] double? FreeCores = null,
    [property: System.Text.Json.Serialization.JsonIgnore] long? FreeMemMb = null,
    [property: System.Text.Json.Serialization.JsonIgnore] long? InUseMb = null)
{
    internal static FleetQueueMeasuredWire? Of(TmanQueueMeasured? m) =>
        m is null || (m.Mode is null && m.Closed is null) ? null
            : new(m.Mode, m.Closed, m.FreeCores, m.FreeMemMb, m.InUseMb);
}

internal sealed record FleetLeaseResourceWire(string Resource, string Kind, int Capacity, List<string> Held, List<string> Queued);

internal sealed record FleetMachineWire(
    string Name, string Role, string Reach, string State, string? Error, long? PolledAt,
    string Host, string Os, string Surface, string? Kind, string? Fit,
    FleetCostWire? Capacity, FleetCostWire? UserReserve,
    List<FleetQueueWire> Queues, List<FleetLeaseResourceWire>? Leases, int? AgentSlots = null,
    // The inventory's ssh destination for it: what the window connects to when the user opens the
    // machine from the rail. Absent when the inventory names none.
    string? Ssh = null,
    // The filesystem holding its home, with HostHealth's level (FleetDisk); absent when not known — unknown, not fine.
    List<BeagleTerm.Capabilities.HostVolume>? Volumes = null,
    // The daemon's verdict on it: a `disk` alert (warning / error) when that volume is under the floor; absent when none.
    List<BeagleTerm.Capabilities.HostAlert>? Alerts = null,
    // Its tman's "trust real use" switch (measured.mode: on | observe | off), as its queues report it; absent from an older tman.
    string? TrustMode = null,
    // Whether its jobs are losing time now, by tman's own judge (TmanPressure): the over-use check's input.
    [property: System.Text.Json.Serialization.JsonIgnore] TmanPressure? Pressure = null,
    // What the host's other surface has booked for work that runs on this one (FleetPairs.FromPeers); absent when nothing.
    FleetCostWire? FromPeer = null,
    // While it does not answer: since when, and when it last did (absent when it never answered this daemon). Absent while it answers.
    long? DownSince = null, long? AnsweredAt = null,
    // How far its clock is ahead of the daemon's (behind: negative); the times it gave are corrected by it. Absent when it is right.
    long? ClockAheadSeconds = null,
    // Why its queue has no cores to give while it runs nothing itself: its sibling has them (NoCoresWhyOf). Absent when it has some.
    string? NoCoresWhy = null,
    // While it does not answer: what was started from here and ran or waited there when it last did (FleetAwayRuns). Absent when nothing was.
    FleetAwayWire? Away = null,
    // True when the inventory says its disk is not to be read: `volumes` is absent because nobody measured, not because a read failed.
    bool? DiskNotMeasured = null,
    // While there is no report of it: true when the machine is there all the same (MachinePoll.Answers).
    bool? Answers = null);

internal sealed record FleetHostWire(string Name, double? Cores, long? MemMb, FleetCostWire? UserReserve, List<string> Surfaces,
    FleetHostRunsWire? Runs = null, FleetSplitWire? Split = null);

internal sealed record FleetOwnerWire(string Host, string? ProcessId, string? Name);

internal sealed record FleetAllocationWire(
    string Id, string Machine, string? Queue, string Kind, string State,
    string? Name, string? Program, Dictionary<string, string> Labels,
    string? AgentSession, string? AgentLabel, string? Parent, FleetOwnerWire? Owner,
    double? Cores, long? MemMb, int? Slots, double? PeakCores, long? PeakMemMb,
    long? QueuedAt, long? AdmittedAt, int? Position, bool Hold, bool Service, bool Exclusive,
    string Source, string? TmanId = null, string? Reason = null, List<string>? Actions = null,
    double? CurrentCores = null,
    // The over-use check's input, not the panel's: it moves every poll, and the snapshot's content (what bumps rev) must not.
    [property: System.Text.Json.Serialization.JsonIgnore] double? CpuSeconds = null,
    FleetOveruseWire? Overuse = null,
    // A run's group (build | test | ci | other) and its wait's attention state (FleetLiveRuns); absent on what is not a run.
    string? Group = null, string? Attention = null,
    string? Repo = null,
    // Repo is only the name of the folder the run started in: nobody said which project it is, and no project priority reaches it.
    bool? RepoIsFolder = null,
    // Where the run came from (FleetOrigins, docs/features/provenance.md): the terminal that started it, when known.
    FleetOriginWire? Origin = null,
    // The over-use check's inputs too: the run's process (a raised booking is held for its life) and its memory now.
    [property: System.Text.Json.Serialization.JsonIgnore] int? Pid = null,
    [property: System.Text.Json.Serialization.JsonIgnore] long? CurrentMemMb = null,
    // The tman run this one is nested in: readers show it inside that run, and the over-use check charges what
    // books nothing itself to that booking (OveruseRule.Subjects).
    string? TmanParentId = null,
    // The `tman run` process that supervises it: where its process ancestry starts (OveruseRule's nesting by tree).
    [property: System.Text.Json.Serialization.JsonIgnore] int? RunnerPid = null,
    // Why a waiting run is not admitted yet (WaitReasonOf): what its queue lacks for it, in words — the why-line's
    // "memory full". Absent on what is not waiting.
    string? WaitReason = null,
    // What its history says (tman's prediction, FleetEstimates): how long such a run takes here and from how many runs;
    // when it is expected to end (running) or start (waiting). Absent where there is no history — never invented.
    double? PredictedWallSeconds = null, int? PredictedRuns = null, long? EstimatedEndAt = null, long? EstimatedStartAt = null,
    // Under way for longer than its usual length. The daemon's verdict, so that no reader works it out from its own clock.
    bool? PastUsual = null,
    // A waiter's place and its controls (tman 0.24, TmanQueueing): priority -9..9, since when it fits by measure but waits
    // on bookings, a start-now request (when, by whom, what it still waits on), tman's predicted cost. (Its wait so far is
    // queuedAt's age: tman's waitedSeconds moves every poll, and what bumps the snapshot's rev must not.)
    int? Priority = null, long? MeasuredSince = null,
    long? StartNowAt = null, string? StartNowBy = null, string? WaitingOn = null,
    long? PredictedMemMb = null, double? PredictedCores = null,
    // A running job: the memory it may still add over its booking's use, and the rest of its usual peak.
    long? ToComeMb = null, long? RestPeakMb = null,
    // The daemon's verdict on a waiter (BottleneckOf): `false` — it fits the room the machine really has and waits only on
    // bookings; `shortage` — the room is really not there. Absent on anything else.
    string? Bottleneck = null,
    // A waiter that holds its queue's reservation: later arrivals that would delay it wait, until ReservedUntil at the latest.
    bool? Reserved = null, long? ReservedUntil = null,
    // Its tman gives the start it stands by, or none: FleetEstimates adds no other.
    [property: System.Text.Json.Serialization.JsonIgnore] bool SaysStart = false,
    // The start it gives is already due: room now. Not a time on the wire, which would be a new one every minute.
    [property: System.Text.Json.Serialization.JsonIgnore] bool StartsNow = false,
    // A lease whose command does nothing while nothing runs on its machine (FleetStuckLeases); absent on anything else.
    FleetStuckWire? Stuck = null);

/// <summary>
/// A lease that looks stuck (<see cref="StuckLeaseRule"/>): <c>since</c> when nothing has happened, whether its command is
/// measured or only the machine's idleness is known (<c>measured</c>), how many wait for the machine, and how far it
/// has gone — <c>started</c> (its holder could not be told yet), <c>told</c>, <c>replied</c> (<c>reply</c>, <c>replyNote</c>),
/// <c>asked</c> (the user: <c>escalated</c> says why), <c>left</c>. <c>incident</c> is what the holder's reply names.
/// </summary>
internal sealed record FleetStuckWire(long Since, bool Measured, string Stage, string Incident, int? Waiting = null,
    string? Reply = null, string? ReplyNote = null, string? Escalated = null);

/// <summary>
/// Where a run or hold came from: how it was traced (<c>label</c> | <c>ancestry</c> | <c>ssh-socket</c> | <c>unknown</c>),
/// the host and terminal (its pane, its agent, its project), and the window's key for that host.
/// </summary>
internal sealed record FleetOriginWire(string Method, string? Host = null, string? ProcessId = null, string? Pane = null,
    string? Agent = null, string? Project = null, string? Name = null, string? HostKey = null, string? Desktop = null,
    // Which session server that is, however its host is addressed: for the daemon's own rules, not the panel's.
    [property: System.Text.Json.Serialization.JsonIgnore] string? HostId = null,
    // Who provably started that terminal on its own host, and the agent among them to tell (TerminalInfo): likewise.
    [property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyList<string>? StartedBy = null,
    [property: System.Text.Json.Serialization.JsonIgnore] string? AgentOver = null);

/// <summary>
/// A run using well over what it booked (<see cref="FleetOveruse"/>): since when, booked vs measured cores,
/// its memory against what it booked when that is over too (<c>reasons</c>: <c>cores</c>, <c>memory</c>), and how far
/// the incident has gone — <c>told</c> (its agent was messaged), <c>replied</c> (the agent answered: <c>reply</c>),
/// <c>asked</c> (the user was asked: <c>escalated</c> says why), <c>left</c>, <c>raised</c> (its booking was raised),
/// <c>watching</c> (over its booking and harming nothing, so nobody is messaged), <c>cancelling</c>. <c>auto</c>: BeagleTerm decided it
/// without asking anyone (FleetOveruse.AutoHandlingOf). <c>owner</c> is the terminal told on this daemon; <c>ownerAddress</c> a message address on
/// another host. <c>incident</c> is what the agent's reply names. <c>need</c> is why somebody has to step in now
/// (<see cref="OveruseRule.NeedOf"/>: <c>waiting</c>, <c>slowed</c>, <c>oom-risk</c>), absent while nobody does.
/// </summary>
internal sealed record FleetOveruseWire(long Since, double Booked, double Measured, string Stage, string? Owner = null,
    string? Incident = null, List<string>? Reasons = null, long? BookedMemMb = null, long? MemMb = null, bool Severe = false,
    string? Reply = null, string? ReplyNote = null, string? Escalated = null, string? OwnerAddress = null, bool Auto = false, string? Need = null);

internal sealed record FleetAgentWire(
    string Id, string Host, string? ProcessId, string Name, string? Tool, string? Activity,
    string? AgentSession, string? ParentId, List<string> ChildIds, List<string> AllocationIds);

internal sealed record FleetSnapshotWire(
    long Rev, long At, string InstanceId,
    List<FleetHostWire> Hosts, List<FleetMachineWire> Machines,
    List<FleetAllocationWire> Allocations, List<FleetAgentWire> Agents,
    string? InventoryProblem = null, FleetUsageWire? Usage = null,
    // Allocations beyond MaxAllocations, not in the list; they are in the hosts' counts. Absent when it is whole.
    int? AllocationsOmitted = null,
    // Services held to account (FleetOveruse, OveruseRule.ServiceOver): the last day's, for the Fleet panel and the state review.
    List<FleetServiceFlagWire>? ServiceFlags = null);

/// <summary>
/// A run booked as a service (<c>tman run --service</c>, which skips the queue) that did not behave as one: <see cref="Kind"/>
/// <c>over-limit</c> (it used more than a service may for minutes; <see cref="Cores"/>/<see cref="MemMb"/> as measured then) or
/// <c>build-shaped</c> (it exited on its own within minutes with a build's cpu; <see cref="CpuSeconds"/> over <see cref="LifeSeconds"/>).
/// Also <c>unproven-process</c>: a process left behind (<see cref="RunId"/> is <c>pid N</c>) whose owner BeagleTerm could not prove, with the <see cref="Reason"/>.
/// And <c>unproven-leftover</c>: something on the disk (<see cref="RunId"/> is its path) that the clean-up could not judge or remove.
/// </summary>
internal sealed record FleetServiceFlagWire(string Kind, string Machine, string RunId, string? Name, long At,
    double? Cores, long? MemMb, double? CpuSeconds, long? LifeSeconds, string? Incident, string? Reason = null);

/// <summary>A terminal of this daemon running an agent, as the process index knows it.</summary>
internal sealed record FleetAgentFact(
    string ProcessId, string Name, string? Tool, string? Activity, string? ParentProcessId, string? SessionLeader, string? AgentSession);

/// <summary>Everything the snapshot is made of, gathered under no lock of the aggregator's own.</summary>
internal sealed record FleetFacts(
    string InstanceId,
    DateTimeOffset At,
    string LocalMachine,
    IReadOnlyList<(FleetMachineSpec Spec, MachinePoll Poll)> Machines,
    IReadOnlyList<FleetLeaseView> Leases,
    IReadOnlyList<FleetResource> Resources,
    IReadOnlyList<FleetHold> Holds,
    IReadOnlyList<FleetAgentFact> Agents,
    IReadOnlyDictionary<string, string> WrappedRuns,  // btop label → this daemon's process id
    string? InventoryProblem = null,
    FleetUsageHistory? Usage = null,     // recent use per machine (FleetUsage.cs); the snapshot buckets it per minute
    TimeSpan? StalledAfter = null,       // how long a run waits before it is `stalled` (FleetLiveRuns.StalledAfter when null)
    BeagleTerm.SessionServer.Capabilities.HostHealthThresholds? DiskThresholds = null); // a machine's free disk is judged by these (HostHealthThresholds.Default when null)

/// <summary>
/// Builds the <c>FleetSnapshot</c> from facts — a pure function, so the merge rules are tested
/// without a tman: tman runs and holds per machine, this daemon's own holds (one allocation each,
/// the tman entry carrying its <c>bthold</c> label folded in), leases, the agent terminals, and the
/// tree that joins them (report-to links and pane sessions for terminals; a subagent hold's holder
/// for subagents; a tman run's <c>agentSession</c> for the agent with that Claude session id).
/// </summary>
internal static class FleetAggregator
{
    internal const int MaxAllocations = 2000;

    public static FleetSnapshotWire Build(FleetFacts f, long rev)
    {
        var machines = new List<FleetMachineWire>();
        var allocations = new List<FleetAllocationWire>();
        var holdsById = f.Holds.ToDictionary(h => h.Id, StringComparer.Ordinal);
        var diskBars = f.DiskThresholds ?? BeagleTerm.SessionServer.Capabilities.HostHealthThresholds.Default;

        foreach (var (spec, poll) in f.Machines)
        {
            var q = poll.Queue;
            FleetCostWire? capacity = q?.HostCores is { } c ? new FleetCostWire(c, q.HostMemMb ?? 0) : null;
            var reserve = q?.UserReserve is { } r ? new FleetCostWire(r.Cores, r.MemMb) : ResolveReserve(spec.UserReserve, capacity);
            var onHost = f.Machines.Where(m => string.Equals(m.Spec.Host, spec.Host, StringComparison.OrdinalIgnoreCase)).ToList();
            // Told apart only where the other surface is in the inventory to be given it: elsewhere a booking would leave the picture.
            var paired = onHost.Any(m => m.Spec.Os != spec.Os);
            var queues = q?.Queues.Select(x => new FleetQueueWire(x.Name, Cost(x.Budget), Cost(x.Booked), Cost(x.Free),
                x.Unattributed is { } u ? new FleetCostWire(u.Cores, u.MemMb) : null,
                x.ExclusiveHeld, x.AdmittedCount, x.WaitingCount, FleetQueueMeasuredWire.Of(x.Measured), paired ? FleetPairs.ForPeer(x) : null)).ToList() ?? [];
            var leases = f.Resources.Where(res => string.Equals(res.Name, spec.Name, StringComparison.OrdinalIgnoreCase))
                .Select(res => new FleetLeaseResourceWire(res.Name, res.Kind, res.Capacity,
                    f.Leases.Where(l => Same(l.Resource, res.Name) && l.State == "held").Select(l => l.Id).ToList(),
                    f.Leases.Where(l => l.State == "queued" && (Same(l.Resource, res.Name) || Same(l.Target, res.Name) || Same(l.Target, res.Kind)))
                        .Select(l => l.Id).ToList()))
                .ToList();
            var volume = poll.Disk is { } disk ? FleetDisk.Volume(disk, diskBars) : null;
            var diskAlerts = poll.Disk is null ? null : FleetDisk.Alerts(poll.Disk, diskBars);
            machines.Add(new FleetMachineWire(spec.Name, spec.Role, spec.Reach == "wsl" ? "local" : spec.Reach, poll.State, poll.Error,
                poll.PolledAt?.ToUnixTimeMilliseconds(), spec.Host, spec.Os, spec.Surface, spec.Kind, spec.Fit,
                capacity, reserve, queues, leases.Count > 0 ? leases : null, spec.AgentSlots, spec.Ssh,
                volume is null ? null : [volume], diskAlerts is { Count: > 0 } ? diskAlerts : null,
                q?.Queues.Select(x => x.Measured?.Mode).FirstOrDefault(m => m is not null), q?.Pressure,
                onHost.Count > 1 ? FleetPairs.FromPeers(onHost.FindIndex(m => ReferenceEquals(m.Spec, spec)), onHost) : null,
                poll.DownSince?.ToUnixTimeMilliseconds(), poll.AnsweredAt?.ToUnixTimeMilliseconds(),
                poll.ClockAhead == TimeSpan.Zero ? null : (long)poll.ClockAhead.TotalSeconds,
                NoCoresWhyOf(q, spec, onHost), DiskNotMeasured: spec.ReadsDisk ? null : true, Answers: poll.Answers ? true : null));

            // tman's runs and holds on this machine, the queue report joined with ls (which has the session and pid).
            var byId = new Dictionary<string, TmanEntry>(StringComparer.Ordinal);
            foreach (var e in q?.Queues.SelectMany(x => x.Entries) ?? [])
                byId[e.Id] = byId.TryGetValue(e.Id, out var seen) ? Booking(seen, e) : e;
            foreach (var run in poll.Runs ?? [])
                byId[run.Id] = byId.TryGetValue(run.Id, out var fromQueue) ? Merge((q is null ? null : PrimaryOf(q, run)) ?? fromQueue, run) : run;
            foreach (var e in byId.Values)
            {
                if (e.Labels.TryGetValue("bthold", out var mine) && holdsById.ContainsKey(FleetHolds.ParseLabel(mine).Id)) continue; // ours (any booking of it), below
                FleetOwnerWire? owner = e.Labels.TryGetValue("btop", out var op) && f.WrappedRuns.TryGetValue(op, out var pid)
                    ? new FleetOwnerWire(f.LocalMachine, pid, null) : null;
                var queue = q?.Queues.FirstOrDefault(x => x.Name == e.Queue);
                var waitReason = e.State == "waiting" ? WaitReasonOf(e, queue) : null;
                var qi = e.Queueing;
                allocations.Add(new FleetAllocationWire(
                    e.Id, spec.Name, e.Queue, KindOf(e), e.State, e.Name, e.Program, new Dictionary<string, string>(e.Labels),
                    e.AgentSession, e.Labels.GetValueOrDefault("agent"), e.Labels.GetValueOrDefault("parent"), owner,
                    e.Cores, e.MemMb, e.Slots, e.PeakCores, e.PeakMemMb,
                    e.QueuedAt?.ToUnixTimeMilliseconds(), e.AdmittedAt?.ToUnixTimeMilliseconds(), e.Position,
                    e.Hold, e.Service, e.Exclusive, "tman", TmanId: e.Id, Actions: ActionsOf(e, poll.State),
                    CurrentCores: e.CurrentCores, CpuSeconds: e.CpuSeconds, Repo: e.Repo, RepoIsFolder: e.Repo is not null && !TmanJson.NamesRepo(e.Labels) ? true : null, Pid: e.Pid, CurrentMemMb: e.CurrentMemMb,
                    TmanParentId: e.ParentId, RunnerPid: e.RunnerPid,
                    WaitReason: waitReason,
                    PredictedWallSeconds: e.PredictedWallSeconds, PredictedRuns: e.PredictedRuns,
                    // tman's own predictions, when it makes them, are the estimate (FleetEstimates fills in only what is absent).
                    // Whole minutes, and only while ahead: tman recomputes them every poll, and a moving estimate would move rev.
                    EstimatedEndAt: e.State != "waiting" && qi?.PredictedEndAt is { } pe && pe > f.At ? ToMinute(pe) : null,
                    EstimatedStartAt: e.State == "waiting" && qi?.PredictedStartAt is { } ps && ps > f.At ? ToMinute(ps) : null,
                    Priority: qi?.Priority,
                    MeasuredSince: e.State == "waiting" ? qi?.MeasuredSince?.ToUnixTimeMilliseconds() : null,
                    StartNowAt: qi?.StartNowAt?.ToUnixTimeMilliseconds(), StartNowBy: qi?.StartNowBy, WaitingOn: qi?.WaitingOn,
                    PredictedMemMb: qi?.PredictedMemMb, PredictedCores: qi?.PredictedCores,
                    ToComeMb: e.State == "waiting" ? null : qi?.ToComeMb, RestPeakMb: e.State == "waiting" ? null : qi?.RestPeakMb,
                    Bottleneck: BottleneckOf(e, queue, waitReason),
                    Reserved: e.State == "waiting" && qi is { Reserved: true } ? true : null,
                    ReservedUntil: e.State == "waiting" && qi is { Reserved: true } ? qi.ReservedUntil?.ToUnixTimeMilliseconds() : null,
                    SaysStart: qi?.SaysStart == true,
                    StartsNow: e.State == "waiting" && qi is { SaysStart: true, PredictedStartAt: { } due } && due <= f.At));
            }
        }

        foreach (var h in f.Holds) allocations.Add(HoldWire(h, f.LocalMachine));

        foreach (var l in f.Leases)
        {
            allocations.Add(new FleetAllocationWire(
                l.Id, l.Resource ?? l.Target, null, l.Kind?.Contains("e2e", StringComparison.OrdinalIgnoreCase) == true ? "e2e" : "other",
                l.State == "held" ? "held" : "queued", null, null,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["target"] = l.Target, ["resourceKind"] = l.Kind ?? "" },
                null, l.Holder.Name, null,
                new FleetOwnerWire(l.Holder.Host == FleetHolder.LocalHost ? f.LocalMachine : l.Holder.Host, l.Holder.ProcessId, l.Holder.Name),
                null, null, null, null, null,
                l.RequestedAt.ToUnixTimeMilliseconds(), l.GrantedAt?.ToUnixTimeMilliseconds(), l.Position,
                Hold: false, Service: false, Exclusive: true, "lease", Reason: l.Reason, Actions: ["cancel"]));
        }
        allocations = FleetEstimates.Apply(allocations, f.At);

        // Builds, tests and CI: each run's group and wait state, summed per host (FleetLiveRuns).
        var hostOfMachine = machines.GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Host, StringComparer.OrdinalIgnoreCase);
        var (marked, runsByHost) = FleetLiveRuns.Apply(allocations, m => hostOfMachine.GetValueOrDefault(m), f.At, f.StalledAfter ?? FleetLiveRuns.StalledAfter);
        // Counted first, cut after: a host's figures are its own however long the list is.
        var omitted = Math.Max(0, marked.Count - MaxAllocations);
        allocations = omitted > 0 ? marked.Take(MaxAllocations).ToList() : marked;

        var agents = BuildAgents(f, allocations);
        var hosts = machines.GroupBy(m => m.Host, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var reserve = g.OrderBy(m => m.Surface == "native" ? 0 : 1).Select(m => m.UserReserve).FirstOrDefault(x => x is not null);
                // The surfaces sharing this hardware, as polled, in the host's order: each side's share, booking and measured use.
                var members = g.Select(m => f.Machines.First(x => string.Equals(x.Spec.Name, m.Name, StringComparison.OrdinalIgnoreCase))).ToList();
                return new FleetHostWire(g.Key,
                    g.Max(m => m.Capacity?.Cores),
                    g.Max(m => m.Capacity?.MemMb),
                    reserve,
                    g.Select(m => m.Name).ToList(),
                    runsByHost.GetValueOrDefault(g.Key),
                    FleetPairs.Split(members, reserve, f.At));
            })
            .ToList();

        return new FleetSnapshotWire(rev, f.At.ToUnixTimeMilliseconds(), f.InstanceId, hosts, machines, allocations, agents, f.InventoryProblem,
            f.Usage?.Wire(f.At, machines, hosts), omitted > 0 ? omitted : null);
    }

    /// <summary>
    /// A surface's budget is what its sibling leaves of the machine, so "0/0" on a healthy Windows box means its WSL side has the
    /// cores. Said in whole cores: tenths would make a new revision of every poll. Bookings and other work can add up to more than
    /// the machine has; the sibling then has all of it, never "10 of 8".
    /// </summary>
    internal static string? NoCoresWhyOf(TmanQueueReport? q, FleetMachineSpec spec, IReadOnlyList<(FleetMachineSpec Spec, MachinePoll Poll)> onHost)
    {
        if (q?.Physical is not { Cores: { } all, Peer: { } peer } || q.Queues.Count == 0 || q.Queues.Any(x => x.Budget.Cores >= 0.1)) return null;
        var has = Math.Round((peer.Booked?.Cores ?? 0) + (peer.Outside?.Cores ?? 0), MidpointRounding.AwayFromZero);
        var sibling = onHost.FirstOrDefault(m => m.Spec.Os != spec.Os).Spec?.Name;   // tman's peer is the side under the other OS
        if (has < 1 || sibling is null) return null;
        return has >= all
            ? FormattableString.Invariant($"{sibling} has all {all:0.#} of the machine's cores")
            : FormattableString.Invariant($"{sibling} has {has} of the machine's {all:0.#} cores");
    }

    private static List<FleetAgentWire> BuildAgents(FleetFacts f, List<FleetAllocationWire> allocations)
    {
        var host = f.LocalMachine;
        var nodes = new Dictionary<string, (FleetAgentFact? Fact, FleetAgentWire Wire)>(StringComparer.Ordinal);
        string IdOf(string processId) => host + "/" + processId;

        foreach (var a in f.Agents)
            nodes[IdOf(a.ProcessId)] = (a, new FleetAgentWire(IdOf(a.ProcessId), host, a.ProcessId, a.Name, a.Tool, a.Activity,
                a.AgentSession, null, [], []));

        // Parents: a proven report-to link, else the pane session's leader — when that is an agent too.
        foreach (var (id, (fact, wire)) in nodes.ToList())
        {
            string? parent = null;
            if (fact!.ParentProcessId is { } pp && nodes.ContainsKey(IdOf(pp))) parent = IdOf(pp);
            else if (fact.SessionLeader is { } sl && sl != fact.ProcessId && nodes.ContainsKey(IdOf(sl))) parent = IdOf(sl);
            if (parent is not null) nodes[id] = (fact, wire with { ParentId = parent });
        }

        // Subagents: each subagent hold under the agent whose terminal holds it.
        foreach (var h in f.Holds.Where(h => h.Spec.Kind == "subagent" && h.State != "ended"))
        {
            var holderPid = h.Spec.Holder is { Host: FleetHolder.LocalHost } x ? x.ProcessId : null;
            var parent = holderPid is not null && nodes.ContainsKey(IdOf(holderPid)) ? IdOf(holderPid) : null;
            var id = "sub/" + h.Id;
            nodes[id] = (null, new FleetAgentWire(id, host, null, h.Spec.AgentLabel ?? "subagent", "claude",
                h.State == "held" ? "working" : "stalled", h.Spec.AgentSession, parent, [], [h.Id]));
        }

        // Allocations: owned by the terminal, held by it, or filed under its Claude session.
        var bySession = nodes.Values.Where(n => n.Fact?.AgentSession is not null)
            .GroupBy(n => n.Fact!.AgentSession!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Wire.Id, StringComparer.Ordinal);
        foreach (var al in allocations)
        {
            string? agentId = null;
            if (al.Owner?.ProcessId is { } op && al.Owner.Host == host && nodes.ContainsKey(IdOf(op))) agentId = IdOf(op);
            else if (al.AgentSession is { } s && bySession.TryGetValue(s, out var bySess)) agentId = bySess;
            if (agentId is null) continue;
            if (al.Source == "beagleterm" && al.Kind == "subagent" && nodes.ContainsKey("sub/" + al.Id)) continue;
            nodes[agentId].Wire.AllocationIds.Add(al.Id);
        }
        foreach (var n in nodes.Values)
            if (n.Wire.ParentId is { } p && nodes.TryGetValue(p, out var parentNode)) parentNode.Wire.ChildIds.Add(n.Wire.Id);
        return nodes.Values.Select(n => n.Wire).OrderBy(w => w.ParentId is null ? 0 : 1).ThenBy(w => w.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Why a waiting run is not admitted, from its booking against its queue's free room: another run holding the
    /// machine alone, then memory, then cores, then the slot count; "behind earlier runs" when it would fit but others
    /// are ahead of it. Null when the queue is not known or nothing explains it.
    /// </summary>
    internal static string? WaitReasonOf(TmanEntry run, TmanQueue? queue)
    {
        if (queue is null) return null;
        if (queue.ExclusiveHeld) return "a run holds the machine alone";
        var free = queue.Free;
        if (run.MemMb is { } mem && mem > free.MemMb) return "memory full";
        if (run.Cores is { } cores && cores > free.Cores + 1e-9) return "cores full";
        if (run.Slots is { } slots && free.Slots is { } freeSlots && slots > freeSlots) return "no free slots";
        if (run.Position is > 1) return "behind earlier runs";
        return null;
    }

    /// <summary>
    /// What the window may do to a tman run: cancel anything live; on a waiter also start it now (<c>tman start-now</c>)
    /// and change its place (<c>tman prio</c>) — the queue controls of tman 0.24, offered only where tman reports a
    /// priority (an older tman has neither command). A machine whose last poll did not answer (<c>stale</c>,
    /// <c>unreachable</c>) is shown as it last was, but offers no queue controls: its waiters may have started or gone,
    /// and the command would only time out.
    /// </summary>
    internal static List<string>? ActionsOf(TmanEntry e, string pollState = "ok") => e.State switch
    {
        "exited" => null,
        "waiting" when e.Queueing?.Priority is not null && pollState == "ok" => ["cancel", "start-now", "prio"],
        _ => ["cancel"],
    };

    private static long ToMinute(DateTimeOffset t) => t.ToUnixTimeMilliseconds() / 60_000 * 60_000;

    /// <summary>
    /// Why a waiter waits, as one word: <c>false</c> (a false bottleneck — tman says it fits the room the machine really
    /// has since <c>measuredSince</c>, so only the bookings hold it), <c>shortage</c> (the room is really not there: tman
    /// measures it and the memory or cores do not fit, or the pressure guard has the queue closed). Null where nobody
    /// measured — an older tman, or one with trust <c>off</c>, knows only that the bookings are full
    /// (<c>waitReason</c> says that) — for a wait on a slot or an exclusive run, for a run that waits only behind others,
    /// and for anything not waiting.
    /// </summary>
    internal static string? BottleneckOf(TmanEntry e, TmanQueue? queue, string? waitReason)
    {
        if (e.State != "waiting") return null;
        if (e.Queueing?.MeasuredSince is not null) return "false";
        if (queue?.Measured?.Closed is not null) return "shortage";
        if (queue?.Measured?.Mode is null or "off") return null;
        return waitReason is "memory full" or "cores full" ? "shortage" : null;
    }

    /// <summary>One of this daemon's holds as an allocation; <paramref name="localMachine"/> names this host.</summary>
    internal static FleetAllocationWire HoldWire(FleetHold h, string localMachine)
    {
        var s = h.Spec;
        var labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["kind"] = s.Kind, ["owner"] = "beagleterm" };
        if (s.AgentLabel is { } al) labels["agent"] = al;
        if (s.Parent is { } pa) labels["parent"] = pa;
        var owner = s.Holder is { } holder
            ? new FleetOwnerWire(holder.Host == FleetHolder.LocalHost ? localMachine : holder.Host,
                holder.Host == FleetRpcHandler.WindowHost ? null : holder.ProcessId, holder.Name)
            : h.BoundProcessId is { } bound ? new FleetOwnerWire(localMachine, bound, null)
            // No holder and not bound yet: the spawn gate's slot for a terminal that has not started.
            // It is this host's, named for the program waiting — never the window's (a window
            // reservation always has the window as its holder, above).
            : new FleetOwnerWire(localMachine, null, s.Program);
        var state = h.State == "held" ? "held" : h.State == "ended" ? "exited" : "waiting";
        return new FleetAllocationWire(
            h.Id, s.Machine, h.BookedQueue, s.Kind, state,
            s.AgentLabel, s.Program, labels, s.AgentSession, s.AgentLabel, s.Parent, owner,
            h.BookedCores, h.BookedMemMb, h.BookedSlots, null, null,
            h.QueuedAt.ToUnixTimeMilliseconds(), h.AdmittedAt?.ToUnixTimeMilliseconds(), h.Position,
            Hold: true, Service: false, Exclusive: false, "beagleterm", TmanId: h.TmanId, Reason: s.Reason,
            Actions: state == "exited" ? null : ["unreserve", "cancel"]);
    }

    /// <summary>A booking's kind: its <c>kind</c> label when it is one of the vocabulary, else <c>other</c>.</summary>
    internal static string KindOf(TmanEntry e) =>
        e.Labels.TryGetValue("kind", out var k) && FleetKinds.Shown.Contains(k) ? k : "other";

    /// <summary>
    /// One run listed in two queues — <c>--also-queue</c> (tman 0.19) admits it in its machine queue and in a slots
    /// queue at once — is two entries with one id: its booking in its own queue, and a slot at zero cores and memory
    /// in the other. Keeping whichever queue was listed last read every five <c>test-run</c> as "booked 0 cores/0M"
    /// (its <c>five-pg</c> slot), and the over-use check asked the user about each (runner-a, 2026-12-16). The run's
    /// booking is the entry in the queue <c>tman ls</c> names (<see cref="PrimaryOf"/>); without that, the larger.
    /// </summary>
    internal static TmanEntry Booking(TmanEntry a, TmanEntry b) =>
        (b.Cores ?? 0) > (a.Cores ?? 0) || ((b.Cores ?? 0) == (a.Cores ?? 0) && (b.MemMb ?? 0) > (a.MemMb ?? 0)) ? b : a;

    /// <summary>The run's entry in the queue its own record names (<c>tman ls</c>'s <c>queue</c>), if that queue lists it.</summary>
    private static TmanEntry? PrimaryOf(TmanQueueReport report, TmanEntry fromLs) =>
        fromLs.Queue is { } own ? report.Queues.FirstOrDefault(x => x.Name == own)?.Entries.FirstOrDefault(e => e.Id == fromLs.Id) : null;

    private static TmanEntry Merge(TmanEntry fromQueue, TmanEntry fromLs) => fromQueue with
    {
        AgentSession = fromQueue.AgentSession ?? fromLs.AgentSession,
        Pid = fromQueue.Pid ?? fromLs.Pid,
        Program = fromQueue.Program ?? fromLs.Program,
        Name = fromQueue.Name ?? fromLs.Name,
        PeakCores = fromQueue.PeakCores ?? fromLs.PeakCores,
        PeakMemMb = fromQueue.PeakMemMb ?? fromLs.PeakMemMb,
        CurrentCores = fromQueue.CurrentCores ?? fromLs.CurrentCores,
        CpuSeconds = fromQueue.CpuSeconds ?? fromLs.CpuSeconds,
        Repo = fromQueue.Repo ?? fromLs.Repo,
        RunnerPid = fromQueue.RunnerPid ?? fromLs.RunnerPid,
        CurrentMemMb = fromQueue.CurrentMemMb ?? fromLs.CurrentMemMb,
        ParentId = fromQueue.ParentId ?? fromLs.ParentId,
        QueuedAt = fromQueue.QueuedAt ?? fromLs.QueuedAt,
        AdmittedAt = fromQueue.AdmittedAt ?? fromLs.AdmittedAt,
        PredictedWallSeconds = fromQueue.PredictedWallSeconds ?? fromLs.PredictedWallSeconds,
        PredictedRuns = fromQueue.PredictedRuns ?? fromLs.PredictedRuns,
        Queueing = fromQueue.Queueing ?? fromLs.Queueing,
        Labels = fromQueue.Labels.Count > 0 ? fromQueue.Labels : fromLs.Labels,
    };

    private static FleetCostWire Cost(TmanCost c) => new(c.Cores, c.MemMb, c.Slots);

    private static FleetCostWire? ResolveReserve(FleetReserve? r, FleetCostWire? capacity)
    {
        if (r is null) return null;
        var cores = r.Cores ?? (r.CoresPercent is { } cp && capacity is not null ? capacity.Cores * cp / 100 : 0);
        var mem = r.MemMb ?? (r.MemPercent is { } mp && capacity is not null ? (long)(capacity.MemMb * mp / 100) : 0);
        return new FleetCostWire(cores, mem);
    }

    private static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The booking kinds (label <c>kind=</c>).</summary>
internal static class FleetKinds
{
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
        { "agent", "subagent", "build", "test", "review", "lint", "e2e", "other" };

    /// <summary>
    /// The kinds a run is SHOWN as: the vocabulary above plus the two only other tools book — <c>ci</c> (a CI
    /// job's <c>fleet-run hold</c>) and <c>job</c> (fleet-run hold's default: a site update's step). They are
    /// never booked from BeagleTerm, so <see cref="All"/> (what a reservation may ask for) does not hold them.
    /// </summary>
    public static readonly IReadOnlySet<string> Shown = new HashSet<string>(All, StringComparer.Ordinal) { "ci", "job" };

    /// <summary>
    /// The kind of a command started by a launcher (op start, a template, a Checks rerun), inferred
    /// from its program and arguments as fleet-run infers <c>--fit</c>. The daemon decides; a caller
    /// may state a kind, which wins when it is one of the vocabulary.
    /// </summary>
    public static string Infer(string? program, IReadOnlyList<string>? args)
    {
        var words = new List<string>();
        if (program is not null) words.Add(program.ToLowerInvariant());
        foreach (var a in (args ?? []).Take(8)) words.Add(a.ToLowerInvariant());
        bool Has(params string[] any) => words.Any(w => any.Any(x => w == x || w.StartsWith(x + ":", StringComparison.Ordinal)));
        bool Contains(params string[] any) => words.Any(w => any.Any(x => w.Contains(x, StringComparison.Ordinal)));
        if (Has("e2e", "e2e1", "playwright") || Contains("e2e")) return "e2e";
        if (Has("eslint", "lint", "clippy", "svelte-check", "check", "ruff", "golangci-lint", "vet", "format", "fmt")) return "lint";
        if (Has("test", "tests", "vitest", "jest", "pytest", "gate", "testf", "affected") || Contains("test")) return "test";
        if (Has("review", "code-review")) return "review";
        if (Has("build", "make", "msbuild", "publish", "compile", "tsc", "cmake", "ninja")) return "build";
        return "other";
    }
}
