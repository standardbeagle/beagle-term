using System.Globalization;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>What the over-use check needs from the daemon. A seam: the tests fake it.</summary>
internal interface IFleetOveruseHost
{
    /// <summary>The current fleet snapshot (the aggregator's, built without registering interest).</summary>
    FleetSnapshotWire Snapshot();

    /// <summary>A terminal's activity (<see cref="ActivityClassifier"/> states), or null when it is not a live process here.</summary>
    string? ActivityOf(string processId);

    /// <summary>The agent to tell about a process's run: the process itself, or the nearest agent that provably started it (an operation reads no notes).</summary>
    string AgentOver(string processId) => processId;

    /// <summary>A note from BeagleTerm into a terminal: its mailbox, or one typed line. True when it landed.</summary>
    Task<bool> SendAsync(string processId, string text, bool typed, CancellationToken ct);

    /// <summary>Posts a question in the window (a daemon-owned surface, listed under To review). True when it is up.</summary>
    bool Ask(OveruseQuestion question);

    /// <summary>Takes a question down (answered, or the episode ended first).</summary>
    void Withdraw(string ownerProcessId, string questionId);

    /// <summary>Cancels a tman run on a machine for the user (<c>tman kill</c>). True when tman took it, or the run had already ended.</summary>
    Task<bool> CancelRunAsync(string machine, string runId, CancellationToken ct);

    /// <summary>Asks for a machine's tman to be polled now.</summary>
    void Wake(string machine);

    /// <summary>
    /// Who places this daemon's bookings, stable across restarts and distinct from any other daemon that watches the
    /// same machines (a plain word). It labels each booking, so a restart finds its own orphans and no one else's.
    /// </summary>
    string Owner { get; }

    /// <summary>A bus event; <paramref name="processId"/> is the subject terminal, if any.</summary>
    void Emit(string type, string? processId, object data);

    /// <summary>
    /// Where a run came from, traced now (core's <c>provenance.of</c>): the terminal that started it, on this daemon
    /// or another host the window reaches. Null when it cannot be traced.
    /// </summary>
    Task<OveruseTrace?> TraceAsync(string machine, string runId, CancellationToken ct);

    /// <summary>A note from BeagleTerm into a terminal on another host's daemon (its mailbox, through the window). Null: handed over, and nobody can say whether it arrived.</summary>
    Task<bool?> SendRemoteAsync(string hostKey, string processId, string text, CancellationToken ct);

    /// <summary>
    /// Books the extra a run uses in its machine's queue (<c>tman hold --running --pid</c>), so the queue stops admitting
    /// work into room it does not have. Returns the new hold's id, or null when tman did not take it. The hold lasts as
    /// long as its pid lives unless <see cref="ReleaseBookingAsync"/> ends it first — and the check always does.
    /// </summary>
    Task<string?> RaiseBookingAsync(string machine, string? queue, int pid, double cores, long memMb, string incident, CancellationToken ct);

    /// <summary>
    /// Ends one booking <see cref="RaiseBookingAsync"/> placed, by its own id (<c>tman release &lt;id&gt;</c>, which refuses
    /// anything that is not a hold). True when tman ended it.
    /// </summary>
    Task<bool> ReleaseBookingAsync(string machine, string holdId, CancellationToken ct);

    /// <summary>
    /// The run's project scanned with fleet-caps on its machine (<see cref="FleetCaps"/>): its root and the settings
    /// found that size workers by the host. Null when it could not be scanned (no root, no scanner, unreachable).
    /// </summary>
    Task<(string Root, IReadOnlyList<string> Findings)?> ScanCapsAsync(string machine, string runId, CancellationToken ct);

    /// <summary>
    /// The ancestors of <paramref name="pids"/> on <paramref name="machine"/>, nearest first, the pid itself first
    /// (core's <c>ProcChain</c> over the machine's tman transport). A pid that is gone is absent.
    /// Null when the machine's processes cannot be read (Windows, unreachable).
    /// </summary>
    Task<IReadOnlyDictionary<int, IReadOnlyList<int>>?> AncestorsAsync(string machine, IReadOnlyList<int> pids, CancellationToken ct);

    /// <summary>
    /// How a run that is no longer listed ended: tman's record of it (<c>tman status &lt;id&gt; --json</c>). Null when it cannot be
    /// read (unreachable, an older tman, no record), and then nothing is concluded from the end.
    /// </summary>
    Task<TmanRunRecord?> EndOfAsync(string machine, string runId, CancellationToken ct) => Task.FromResult<TmanRunRecord?>(null);
}

/// <summary>
/// The terminal a run traces back to. <see cref="Local"/>: a terminal of this daemon (<see cref="ProcessId"/> is its id);
/// else <see cref="HostKey"/> names its host for a message (<c>&lt;hostKey&gt;/&lt;processId&gt;</c>).
/// </summary>
internal sealed record OveruseTrace(bool Local, string ProcessId, string? HostKey, string? Name, string How);

/// <summary>A question for the user. <see cref="OwnerProcessId"/> is the terminal it is shown on, or <see cref="FleetOveruse.WindowOwner"/>.</summary>
internal sealed record OveruseQuestion(string Id, string OwnerProcessId, string Title, string Markdown, IReadOnlyList<OveruseChoice> Choices);

internal sealed record OveruseChoice(string Id, string Label, string Style);

/// <summary>
/// The over-use policy, in one place (docs/features/fleet-allocation.md, "Over-use"). A tman run is over its booking
/// when, on every observation for at least <see cref="SustainFor"/> across at least <see cref="MinObservations"/>
/// polls, EITHER the cores it measurably keeps busy exceed <see cref="Threshold"/> — booked × <see cref="Factor"/>
/// AND booked + <see cref="Slack"/>, so a 1-core booking is not flagged under 3 cores and an 8-core one not under 12 —
/// OR its memory exceeds <see cref="MemThreshold"/> — booked × <see cref="MemFactor"/> and booked +
/// <see cref="MemSlackMb"/>. The cores measure is the MEAN over the interval between two polls (tman's
/// <c>cpuSeconds</c> delta over the elapsed time) and only for a run seen once so far tman's <c>currentCores</c>
/// (a 1-second sample, which a compile burst can spike); memory is tman's <c>currentMemMb</c>. An episode ends after
/// <see cref="EndAfter"/> observations in a row under both, or when the run is gone.
/// <para>Being over is not a reason to message anyone: some over-commitment is expected, and it is recorded and drawn in the
/// Fleet panel. <see cref="NeedOf"/> decides when somebody has to step in.</para>
/// </summary>
internal static class OveruseRule
{
    /// <summary>Proportional headroom: a capped tool still overshoots a little (the compiler server, GC threads).</summary>
    internal const double Factor = 1.5;
    /// <summary>Absolute headroom, so a small booking is not flagged for a core or two of noise.</summary>
    internal const double Slack = 2.0;
    internal const double MemFactor = 1.25;
    internal const long MemSlackMb = 512;
    internal const int MinObservations = 2;
    internal const int EndAfter = 2;
    /// <summary>Restore, link and test-discovery bursts are seconds long and the cores measure is a mean between polls; a tool running uncapped does not stop.</summary>
    internal static readonly TimeSpan SustainFor = TimeSpan.FromSeconds(60);
    /// <summary>The shortest interval a cpu delta is trusted over.</summary>
    internal static readonly TimeSpan MinMeanSpan = TimeSpan.FromSeconds(10);

    // ---- when somebody has to step in ----------------------------------------------------------------
    // Being over a booking is expected and harms nothing by itself: it is recorded and drawn in the panel. Somebody is
    // messaged only for one of three harms (NeedOf). The limits come from one week of a real fleet (2026-12-14..20: 1,186
    // incidents on five machines, 1,031 of which messaged somebody), replayed against its runs and tman's pressure records.

    /// <summary>Other work waits because of it (<see cref="KeptOut"/>).</summary>
    internal const string Waiting = "waiting";
    /// <summary>The machine is measurably slowed on what it is over on.</summary>
    internal const string Slowed = "slowed";
    /// <summary>A severe spike: the machine is about to run out of memory.</summary>
    internal const string OomRisk = "oom-risk";

    /// <summary>
    /// How long one waiting run must have been kept out by the excess. It is tman's own starvation bound, the point where its
    /// queue stops letting others pass a waiter, and most waits are over before it: on the busiest runner three in four
    /// ended within 4 minutes, and the median incident lasted one to two.
    /// </summary>
    internal static readonly TimeSpan WaitLimit = TimeSpan.FromMinutes(5);
    /// <summary>
    /// How long tman must have reported pressure without a break. Its flag outlives the trouble by a quiet minute, so this is a
    /// minute or more of real slowdown. In that week the flag came on eight times: five blips of 75 to 115 s, and three that
    /// lasted, of 147 s, 449 s and 81 minutes.
    /// </summary>
    internal static readonly TimeSpan SlowedFor = TimeSpan.FromMinutes(2);
    /// <summary>
    /// The share of a machine's memory that must stay available. The runner with the least to spare never had under 47%
    /// available in a full working day, so a tenth is far outside ordinary load and still leaves time to act.
    /// </summary>
    internal const double OomAvailableShare = 0.10;
    /// <summary>Where tman does not say what is in use, memory this far over its booking and this much of the machine is taken as the risk.</summary>
    internal const double OomMemFactor = 2.0;
    internal const double OomMemShare = 0.25;

    /// <summary>Machine-wide load nobody booked counts as large from this many cores, or a quarter of the machine.</summary>
    internal const double UnattributedFloor = 4;
    internal const double UnattributedShare = 0.25;

    public static double Threshold(double booked) => Math.Max(Math.Max(booked, 0) * Factor, Math.Max(booked, 0) + Slack);

    // ---- a service booking --------------------------------------------------------------------------
    // tman run --service skips the queue at a floor near nothing (LaunchBooking): right for a server or a watcher, which
    // runs and waits, and a way to jump the queue for anything else. A service is therefore held to what a service is,
    // here rather than in a skill: no slack over its floor, a small absolute limit, and a short life with a build's cpu
    // flagged when it ends.

    /// <summary>Somebody has to step in: a service has used more than a service may for <see cref="ServiceOverFor"/>.</summary>
    internal const string ServiceOver = "service-over";
    /// <summary>The state review's list (<see cref="FleetServiceFlagWire.Kind"/>): over what a service may use, sustained.</summary>
    internal const string ServiceOverLimit = "over-limit";
    /// <summary>The state review's list: exited on its own within minutes, having done a build's work.</summary>
    internal const string ServiceBuildShaped = "build-shaped";
    /// <summary>The state review's list: a process left behind whose owner could not be proven, a fault of BeagleTerm's records.</summary>
    internal const string UnprovenProcess = "unproven-process";
    internal const string UnprovenLeftover = "unproven-leftover";
    /// <summary>What a service may use whatever it booked below it: a server answering requests stays well under.</summary>
    internal const double ServiceCoresLimit = 0.5;
    internal const long ServiceMemLimitMb = 512;
    /// <summary>How long over before somebody is told: a server's start-up, a cache warming, a burst of requests are shorter.</summary>
    internal static readonly TimeSpan ServiceOverFor = TimeSpan.FromMinutes(2);
    /// <summary>A service that ends within this of being seen first is short-lived; a server runs for hours.</summary>
    internal static readonly TimeSpan ServiceShortLife = TimeSpan.FromMinutes(10);
    /// <summary>The cpu that makes a short-lived service a build: a quarter of a core on average, and more than a server's start-up.</summary>
    internal const double BuildShapedMeanCores = 0.25;
    internal const double BuildShapedCpuSeconds = 5;

    /// <summary>The cores a service is over at: its floor when it booked more, else <see cref="ServiceCoresLimit"/>.</summary>
    public static double ServiceThreshold(double booked) => Math.Max(Math.Max(booked, 0), ServiceCoresLimit);

    /// <summary>The memory a service is over at: its floor when it booked more, else <see cref="ServiceMemLimitMb"/>.</summary>
    public static double ServiceMemThreshold(long? bookedMb) => Math.Max(bookedMb ?? 0, ServiceMemLimitMb);

    /// <summary>
    /// Whether a run ended ON ITS OWN, as tman recorded it: it exited, and nobody ended it — not its owner (<c>tman kill</c>, a
    /// Ctrl+C, a SIGTERM or SIGKILL from the agent that started it), not tman (a limit, a reap), not a move. A dev server
    /// booked with --service that its agent stops after a test run did a service's job; only one that finishes by itself was
    /// work that ends. Unknown (no record) is not on its own.
    /// </summary>
    public static bool EndedOnItsOwn(TmanRunRecord? end) =>
        end is not null
        && end.Outcome.Outcome != RunOutcome.Cancelled
        && end.EndReason is null or "exit"
        && string.IsNullOrEmpty(end.KillReason)
        && end.ExitCode is { } code && !StoppedBySignal(code);

    /// <summary>An exit that says the process was stopped: SIGINT, SIGKILL, SIGTERM (128 + n, or tman's -n), or a Windows Ctrl+C.</summary>
    private static bool StoppedBySignal(int code) => code is 130 or 137 or 143 or -2 or -9 or -15 or RunOutcome.WindowsControlCExit;

    /// <summary>A service that ended after <paramref name="life"/> having used <paramref name="cpuSeconds"/>: was it a build?</summary>
    public static bool BuildShapedService(TimeSpan life, double? cpuSeconds) =>
        life > TimeSpan.Zero && life <= ServiceShortLife && cpuSeconds is { } cpu
        && cpu >= BuildShapedCpuSeconds && cpu / life.TotalSeconds >= BuildShapedMeanCores;

    /// <summary>The memory over which a run is over its booking; null when it booked none (nothing to be over).</summary>
    public static double? MemThreshold(long? bookedMb) =>
        bookedMb is > 0 and { } b ? Math.Max(b * MemFactor, b + MemSlackMb) : null;

    /// <summary>What is available on the machine by its tman's measure, or null where it does not say.</summary>
    public static long? AvailableMb(FleetMachineWire machine) =>
        machine.Capacity?.MemMb is > 0 and { } total && machine.Queues.Select(q => q.Measured?.InUseMb).FirstOrDefault(u => u is not null) is { } used
            ? Math.Max(0, total - used) : null;

    /// <summary>
    /// An OOM risk, for a run over its memory booking (or a large one that booked none): what is available is under <see cref="OomAvailableShare"/> of the
    /// machine, or less than the run has already grown past its booking (one more such growth exhausts it). Where the machine's
    /// use is not measured, the run's own size has to stand for it.
    /// </summary>
    public static bool RisksOom(long? memMb, long? bookedMb, long? machineMemMb, long? availableMb)
    {
        if (memMb is not { } m || machineMemMb is not (> 0 and { } total)) return false;
        // A run that booked no memory is over nothing; only a large one is the one to ask.
        if (MemThreshold(bookedMb) is { } over ? m <= over : m < total * OomMemShare) return false;
        return availableMb is { } left
            ? left < total * OomAvailableShare || (bookedMb is > 0 and { } b && left < m - b)
            : m >= total * OomMemShare && m >= (bookedMb ?? 0) * OomMemFactor;
    }

    /// <summary>
    /// Whether the excess is what keeps <paramref name="waiter"/> out: it does not fit what its queue has free, and would
    /// if the runs over their bookings gave back what they use beyond them (<paramref name="excessCores"/>,
    /// <paramref name="excessMemMb"/>, the whole machine's), on something this run is over on. A queue its pressure guard
    /// closed is kept shut by the memory in use, so by a run over on memory. A waiter that fits already waits for its place in
    /// line, and one that would not fit either way waits for bookings: neither is this run's doing.
    /// </summary>
    public static bool KeptOut(FleetAllocationWire waiter, FleetQueueWire queue, double excessCores, long excessMemMb, bool coresOver, bool memOver)
    {
        if (queue.Measured is { Mode: "on", Closed: not null }) return memOver;
        var measured = queue.Measured is { Mode: "on", FreeCores: not null, FreeMemMb: not null };
        var freeCores = measured ? queue.Measured!.FreeCores!.Value : queue.Free.Cores;
        var freeMem = measured ? queue.Measured!.FreeMemMb!.Value : queue.Free.MemMb;
        // Admission by measure goes by what a run is expected to use, where that is less than it booked.
        var cores = measured ? Math.Min(waiter.Cores ?? 0, waiter.PredictedCores ?? double.MaxValue) : waiter.Cores ?? 0;
        var mem = measured ? Math.Min(waiter.MemMb ?? 0, waiter.PredictedMemMb ?? long.MaxValue) : waiter.MemMb ?? 0;
        var (shortCores, shortMem) = (cores > freeCores, mem > freeMem);
        if (cores > freeCores + excessCores || mem > freeMem + excessMemMb) return false;
        return (shortCores && coresOver) || (shortMem && memOver);
    }

    /// <summary>
    /// Why somebody has to step in, or null: the one place that decides it. The worst first. A service over what a service may
    /// use (<paramref name="serviceOverFor"/>, how long it has been) needs somebody by itself: it took room without queueing for it.
    /// <paramref name="keptOutFor"/> is
    /// how long the waiter kept out longest has been; <paramref name="memSlowFor"/> and <paramref name="cpuSlowFor"/> how long
    /// the machine's tman has reported that pressure without a break.
    /// </summary>
    public static string? NeedOf(bool oomRisk, TimeSpan? memSlowFor, TimeSpan? cpuSlowFor, TimeSpan? keptOutFor, bool coresOver, bool memOver,
        TimeSpan? serviceOverFor = null) =>
        oomRisk ? OomRisk
        : (memOver && memSlowFor >= SlowedFor) || (coresOver && cpuSlowFor >= SlowedFor) ? Slowed
        : keptOutFor >= WaitLimit ? Waiting
        : serviceOverFor >= ServiceOverFor ? ServiceOver
        : null;

    public static double UnattributedThreshold(double? capacityCores) =>
        Math.Max(UnattributedFloor, (capacityCores ?? 0) * UnattributedShare);

    /// <summary>
    /// The machine's load nobody booked. tman reports <c>unattributed</c> PER QUEUE — the host's load less the runs
    /// admitted in THAT queue — so a queue with nothing admitted (runner-a's <c>rust-test</c>) reports every booked
    /// core on the machine as nobody's. It was read off the first queue listed, and runner-a's booked test runs came
    /// back as "10.7 cores busy outside any tman run" 66 times in a day. Every queue's figure is at least the
    /// machine's true one, so the smallest is the closest (exact when one queue holds every admitted run).
    /// </summary>
    public static FleetCostWire? MachineUnattributed(FleetMachineWire machine) =>
        machine.Queues.Select(q => q.Unattributed).Where(u => u is not null).MinBy(u => u!.Cores);

    /// <summary>
    /// Room on the machine for a raised booking of <paramref name="cores"/> and <paramref name="memMb"/>: nothing
    /// waits in the run's queue and its free cores and memory hold the raise. Raising into a queue others wait in
    /// would book their room for this run; that is the user's call.
    /// </summary>
    public static bool HasRoom(FleetMachineWire machine, string? queue, double cores, long? memMb)
    {
        var q = machine.Queues.FirstOrDefault(x => string.Equals(x.Name, queue ?? "default", StringComparison.Ordinal));
        return q is not null && q.WaitingCount == 0 && q.Free.Cores >= cores && q.Free.MemMb >= (memMb ?? 0);
    }

    /// <summary>
    /// Whether an extra booking adds anything tman does not already charge. tman charges a RUN the larger of its booking
    /// and what its tree uses now (<c>Admission.ChargeOf</c>), so topping one up counts the excess twice. A HOLD has no
    /// process of its own and the runs nested in it book nothing, so their use is charged as the host's outside load
    /// (what the host uses less what the admitted runs account for) — when tman can measure the host. Only a hold on a
    /// machine whose load tman cannot measure is charged its booking alone.
    /// </summary>
    public static bool TopUpNeeded(bool hold, bool loadMeasured) => hold && !loadMeasured;

    /// <summary>A running tman run (not a hold, a reservation, or an agents-queue slot).</summary>
    public static bool Eligible(FleetAllocationWire a) =>
        a.Source == "tman" && !a.Hold && a.State == "running" && !AgentSlot(a);

    private static bool AgentSlot(FleetAllocationWire a) =>
        string.Equals(a.Queue, FleetAllocations.AgentsQueue, StringComparison.Ordinal) || a.Kind is "agent" or "subagent";

    /// <summary>A run that holds a booking of its own: admitted in a queue, or a hold, or costing anything.</summary>
    public static bool Books(FleetAllocationWire a) =>
        a.Hold || (a.Queue is not null && a.AdmittedAt is not null) || a.Cores is > 0 || a.MemMb is > 0;

    /// <summary>How far up a chain of nested runs is followed (a chain longer than this is not a real one).</summary>
    internal const int MaxNesting = 16;

    /// <summary>
    /// What the check judges on one machine: each BOOKING with everything that runs under it. A <c>tman run</c>
    /// started inside another run's tree (the tman shims put every <c>go</c>/<c>dotnet</c> of a fleet-run through
    /// one) is NESTED: tman records its <c>parentId</c>, it books nothing of its own, and it uses the booking it runs
    /// in. Judged alone it is "N cores against 0 booked" — the false incident this exists to stop. So a nested run is
    /// charged to its outermost listed ancestor, the subject's use is the larger of that ancestor's own measure and
    /// the sum of its running nested runs' (whether tman's tree of the outer run includes the nested ones or not,
    /// neither is counted twice; a run nested in a running nested run is in that run's tree, so only the nearest
    /// are summed), and only the outer booking is compared against it. The outer booking is a running
    /// run, or an admitted hold that has a nested run running in it (a <c>fleet-run hold</c>; tman measures nothing
    /// for a hold itself). A nested run under an agent's slot is that slot's, which this check does not judge; one
    /// whose parent is not listed (it exited, or is another machine's) is judged on its own.
    ///
    /// <para>tman knows a run is nested only from <c>TMAN_RUN_ID</c>, and a script may clear it on purpose: five's
    /// <c>admit-test.sh</c> runs under a <c>test</c> alias that books nothing and starts its real work with
    /// <c>env -u TMAN_RUN_ID tman run --queue default --alias test-run</c>, so the work queues for its own booking.
    /// tman then records no <c>parentId</c>, while its tree of <c>test</c> still holds <c>test-run</c>'s: judged on
    /// its own, <c>test</c> was "9 cores against 0 booked" (343 questions in a day on runner-a and runner-b).
    /// <paramref name="enclosedBy"/> is the nesting the process tree shows (a run id → the run whose tree its runner
    /// was found in, <see cref="Enclosures"/>). A run so enclosed that books nothing is nested as if tman had said so;
    /// one with a booking of its own is judged against it, and its use is taken OUT of the run whose tree holds it,
    /// so that run is judged on what is left — never the same cores twice.</para>
    /// </summary>
    public static IReadOnlyList<OveruseSubject> Subjects(IEnumerable<FleetAllocationWire> machineAllocations,
        IReadOnlyDictionary<string, string>? enclosedBy = null)
    {
        var tman = machineAllocations.Where(a => a.Source == "tman").ToList();
        var byId = new Dictionary<string, FleetAllocationWire>(StringComparer.Ordinal);
        foreach (var a in tman) byId.TryAdd(IdOf(a), a);
        string? ParentOf(FleetAllocationWire a) =>
            a.TmanParentId is { } p && byId.ContainsKey(p) ? p
            : enclosedBy?.GetValueOrDefault(IdOf(a)) is { } e && byId.ContainsKey(e) && !Books(a) ? e
            : null;
        FleetAllocationWire RootOf(FleetAllocationWire a)
        {
            var at = a;
            var seen = new HashSet<string>(StringComparer.Ordinal) { IdOf(a) };
            for (var i = 0; i < MaxNesting && ParentOf(at) is { } p && seen.Add(p); i++) at = byId[p];
            return at;
        }
        var nestedOf = new Dictionary<string, List<FleetAllocationWire>>(StringComparer.Ordinal);
        var roots = new List<FleetAllocationWire>();
        foreach (var a in tman)
        {
            var root = RootOf(a);
            if (ReferenceEquals(root, a)) { roots.Add(a); continue; }
            if (a.State != "running") continue;
            (nestedOf.TryGetValue(IdOf(root), out var l) ? l : nestedOf[IdOf(root)] = []).Add(a);
        }
        // A run nested in a RUNNING nested run is inside that run's tree, so its use is already in its parent's measure:
        // summing both counted a chain twice. fleet-run's `tman gate` -> the gate's shimmed `dotnet test` read 8.9 cores
        // against 2 booked on runner-a (2026-12-19) while the job's scope held all of it to a 4.5-core quota. Only the
        // nested runs nearest the root are summed, and one whose nested parent is not running (it ended, so the child
        // left its tree) stands for itself.
        bool Summed(FleetAllocationWire n, string rootId) =>
            ParentOf(n) is not { } p || p == rootId || byId[p].State != "running";
        var use = new Dictionary<string, (FleetAllocationWire Run, int Nested, double? Cpu, double? Cores, long? Mem)>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            var nested = nestedOf.GetValueOrDefault(IdOf(root)) ?? [];
            var judged = Eligible(root) || (root.Hold && root.State == "held" && nested.Count > 0 && !AgentSlot(root));
            if (!judged) continue;
            var summed = nested.Where(n => Summed(n, IdOf(root))).ToList();
            use[IdOf(root)] = (root, nested.Count,
                Larger(root.CpuSeconds, Sum(summed.Select(n => n.CpuSeconds))),
                Larger(root.CurrentCores, Sum(summed.Select(n => n.CurrentCores))),
                Larger(root.CurrentMemMb, Sum(summed.Select(n => n.CurrentMemMb))));
        }
        // A booked run inside another run's tree: what it uses is not the enclosing run's to answer for.
        var carved = use.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        foreach (var (id, inner) in use)
        {
            if (enclosedBy?.GetValueOrDefault(id) is not { } e || !byId.TryGetValue(e, out var encloser)) continue;
            var outer = IdOf(RootOf(encloser));
            if (outer == id || !carved.TryGetValue(outer, out var o)) continue;
            carved[outer] = o with { Cpu = Less(o.Cpu, inner.Cpu), Cores = Less(o.Cores, inner.Cores), Mem = Less(o.Mem, inner.Mem) };
        }
        return carved.Values.Select(v => new OveruseSubject(v.Run, v.Nested, v.Cpu, v.Cores, v.Mem)).ToList();
    }

    private static string IdOf(FleetAllocationWire a) => a.TmanId ?? a.Id;

    /// <summary>
    /// Which listed run's process tree each run was started in: the nearest ancestor of its runner (else its own
    /// process) that is another run's process or runner. <paramref name="ancestors"/> is each start pid's chain,
    /// nearest first, as <see cref="IFleetOveruseHost.AncestorsAsync"/> reads it. A run found in no other's tree is
    /// absent.
    /// </summary>
    public static Dictionary<string, string> Enclosures(IReadOnlyList<FleetAllocationWire> runs, IReadOnlyDictionary<int, IReadOnlyList<int>> ancestors)
    {
        var ownerOf = new Dictionary<int, string>();
        foreach (var r in runs)
        {
            if (r.Pid is > 0 and var p) ownerOf.TryAdd(p, IdOf(r));
            if (r.RunnerPid is > 0 and var rp) ownerOf.TryAdd(rp, IdOf(r));
        }
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in runs)
        {
            if (StartPid(r) is not { } start || !ancestors.TryGetValue(start, out var chain)) continue;
            foreach (var pid in chain)
                if (ownerOf.TryGetValue(pid, out var owner) && owner != IdOf(r)) { found[IdOf(r)] = owner; break; }
        }
        return found;
    }

    /// <summary>Where a run's ancestry is read from: its runner (the `tman run` its starter ran), else its process.</summary>
    public static int? StartPid(FleetAllocationWire r) => r.RunnerPid is > 0 ? r.RunnerPid : r.Pid is > 0 ? r.Pid : null;

    private static double? Less(double? a, double? b) => a is { } x ? Math.Max(0, x - (b ?? 0)) : null;
    private static long? Less(long? a, long? b) => a is { } x ? Math.Max(0, x - (b ?? 0)) : null;

    private static double? Sum(IEnumerable<double?> xs)
    {
        double? sum = null;
        foreach (var x in xs) if (x is { } v) sum = (sum ?? 0) + v;
        return sum;
    }

    private static long? Sum(IEnumerable<long?> xs)
    {
        long? sum = null;
        foreach (var x in xs) if (x is { } v) sum = (sum ?? 0) + v;
        return sum;
    }

    private static double? Larger(double? a, double? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
    private static long? Larger(long? a, long? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
}

/// <summary>
/// One booking the check judges (<see cref="OveruseRule.Subjects"/>): its outer allocation, how many nested runs run
/// in it, and its use, theirs included.
/// </summary>
internal sealed record OveruseSubject(FleetAllocationWire Run, int Nested, double? CpuSeconds, double? CurrentCores, long? CurrentMemMb);

/// <summary>One subject's measurements: a run's cores, or a machine's unattributed load.</summary>
internal sealed class OveruseMeter
{
    internal enum Change { None, Start, End }

    public DateTimeOffset? LastAt { get; private set; }
    private double? _lastCpu;
    private DateTimeOffset? _overSince;
    private int _overCount, _underCount;

    public double? Measured { get; private set; }
    public long? MemMb { get; private set; }
    /// <summary>What the latest reading over was over on: cores, memory, or both.</summary>
    public bool CoresOver { get; private set; }
    public bool MemOver { get; private set; }
    /// <summary>A streak over the threshold is open (the machine is worth polling at full rate).</summary>
    public bool Suspect => _overSince is not null;
    /// <summary>Since when it has been over without a break, or null.</summary>
    public DateTimeOffset? OverSince => _overSince;

    /// <summary>
    /// One poll's reading at <paramref name="at"/>. A poll already seen changes nothing. Over is cores over
    /// <paramref name="threshold"/> or memory over <paramref name="memThreshold"/> (when there is one).
    /// A <paramref name="spike"/> (memory about to run out) starts at once: memory is a level, not a rate, and by the time
    /// it has been sustained the machine is gone.
    /// </summary>
    public Change Observe(DateTimeOffset at, double? cpuSeconds, double? sample, double threshold, bool inEpisode,
        long? memMb = null, double? memThreshold = null, bool spike = false)
    {
        if (LastAt is { } last && at <= last) return Change.None;
        double? measured = null;
        DateTimeOffset spanStart = at;
        if (cpuSeconds is { } cpu && _lastCpu is { } prevCpu && LastAt is { } prevAt
            && at - prevAt >= OveruseRule.MinMeanSpan && cpu >= prevCpu)
        {
            measured = (cpu - prevCpu) / (at - prevAt).TotalSeconds;
            spanStart = prevAt;
        }
        else if (sample is { } s) measured = s;
        LastAt = at;
        _lastCpu = cpuSeconds ?? _lastCpu;
        if (measured is null && memMb is null) return Change.None;
        if (measured is { } m) Measured = Math.Round(m, 1);
        if (memMb is { } mem) MemMb = mem;

        var coresOver = measured is { } c && c > threshold;
        var memOver = memMb is { } mm && memThreshold is { } mt && mm > mt;
        if (coresOver || memOver)
        {
            CoresOver = coresOver;
            MemOver = memOver;
            _overSince ??= spanStart;
            _overCount++;
            _underCount = 0;
            if (spike && !inEpisode) return Change.Start;
            return !inEpisode && at - _overSince.Value >= OveruseRule.SustainFor && _overCount >= OveruseRule.MinObservations
                ? Change.Start : Change.None;
        }
        _overSince = null;
        _overCount = 0;
        CoresOver = MemOver = false;
        if (!inEpisode) return Change.None;
        return ++_underCount >= OveruseRule.EndAfter ? Change.End : Change.None;
    }
}

/// <summary>
/// The fleet's over-use check (docs/features/fleet-allocation.md, "Over-use"). On the aggregating daemon it reads
/// the snapshot every <see cref="TickEvery"/>, measures every running tman run against what it booked
/// (<see cref="OveruseRule"/>), and runs one INCIDENT per offence. The agent that started the run is told first —
/// found by the run's labels, else traced through core's provenance (<see cref="IFleetOveruseHost.TraceAsync"/>),
/// on this daemon or another host — but only once somebody has to step in (<see cref="OveruseRule.NeedOf"/>: other work
/// waits because of it, the machine is slowed, or it is about to run out of memory): with which of these it is and its
/// numbers, what the run booked and uses, the options (kill it, let it finish, fix the booking for future runs, restart it
/// fixed) and how to answer (<c>bctl fleet overuse reply</c>). The user is asked only when that fails
/// (<see cref="EscalationOf"/>). One question at a time, with a recommended choice; it is taken down when the run ends or
/// drops back under, or when nobody has to step in any more (<see cref="StandDown"/>). An incident that harms nothing is left running and watched (<see cref="AutoHandlingOf"/>). Load nobody booked (tman's
/// <c>unattributed</c>) has no one to tell and nothing to decide: it is logged and announced, never asked about.
/// </summary>
internal sealed class FleetOveruse : IDisposable
{
    internal static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(5);
    /// <summary>How long the agent has to answer (or, having said it killed the run, to have done it) before the user is asked.</summary>
    internal static readonly TimeSpan EscalateAfter = TimeSpan.FromMinutes(5);
    /// <summary>The same for a severe incident: long enough for an idle agent to read the note and kill the run, short against an OOM.</summary>
    internal static readonly TimeSpan SevereEscalateAfter = TimeSpan.FromMinutes(1);
    /// <summary>How often a machine with a suspect run is polled (its own interval may be the idle 5 minutes).</summary>
    internal static readonly TimeSpan SuspectPollEvery = FleetAllocations.RemoteInterval;

    [Events.DaemonEventType]
    internal const string EventType = "fleet.overuse";
    internal const string QuestionIdPrefix = "beagle-overuse-";
    internal const string IncidentPrefix = "ov-";
    /// <summary>The owner of a question no terminal of this daemon can carry: the Fleet panel shows it.</summary>
    internal const string WindowOwner = "fleet-overuse";
    internal const string SenderName = "BeagleTerm fleet";
    internal const string CancelChoice = "cancel";
    internal const string LeaveChoice = "leave";
    internal const string RaiseChoice = "raise";
    internal const string OkChoice = "ok";

    /// <summary>What an agent may answer (<c>bctl fleet overuse reply &lt;incident&gt; --action …</c>).</summary>
    internal const string Killed = "killed";
    internal const string Finishing = "finishing";
    internal const string FixedFuture = "fixed-future";
    internal const string Restarting = "restarting";
    internal const string NeedsUser = "needs-user";
    internal static readonly string[] Actions = [Killed, Finishing, FixedFuture, Restarting, NeedsUser];
    internal const int MaxNoteChars = 500;
    /// <summary>Ended incidents still accept a late reply (and say it changed nothing).</summary>
    private const int EndedKept = 64;

    /// <summary><c>fleet-overuse "off"</c>: nothing new is taken up. An incident that was begun goes on to its end, and a booking raised is still taken back.</summary>
    internal static bool TakesUp => Settings.ServerSettings.Current.FleetOveruse;

    private readonly IFleetOveruseHost _host;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, OveruseMeter> _meters = new(StringComparer.Ordinal);
    /// <summary>machine → since when its tman has reported memory / cpu pressure without a break.</summary>
    private readonly Dictionary<string, (DateTimeOffset? Memory, DateTimeOffset? Cpu)> _slowSince = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Episode> _episodes = new(StringComparer.Ordinal);
    /// <summary>machine/run → the run whose process tree holds it ("" for none), read once per run (<see cref="ResolveAsync"/>).</summary>
    private readonly Dictionary<string, string> _enclosure = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Booking> _bookings = new(StringComparer.Ordinal);
    /// <summary>
    /// Holds released, with the machine and when. A machine is polled on its own interval, so any number of ticks read the
    /// same snapshot, which still lists a hold released since: the sweep leaves it until a snapshot polled AFTER the
    /// release is read, and releases it again only if that one still lists it.
    /// </summary>
    private readonly Dictionary<string, (string Machine, DateTimeOffset At)> _released = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _releaseRetry = new(StringComparer.Ordinal);
    private readonly Queue<Episode> _ended = new();
    /// <summary>machine/run → each running service as last seen, to judge it when it ends (<see cref="OveruseRule.BuildShapedService"/>).</summary>
    private readonly Dictionary<string, ServiceSeen> _services = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The state review's list: services flagged, newest last, bounded by count and age.</summary>
    private readonly List<FleetServiceFlagWire> _serviceFlags = [];
    /// <summary>This computer's name in the snapshot, as last seen.</summary>
    private string? _localMachine;
    internal const int ServiceFlagsKept = 64;
    internal static readonly TimeSpan ServiceFlagsFor = TimeSpan.FromHours(24);

    internal sealed record ServiceSeen(string Key, string Machine, FleetAllocationWire Run, DateTimeOffset FirstAt, DateTimeOffset LastAt, double? CpuSeconds);
    private readonly SemaphoreSlim _ticking = new(1, 1);
    private readonly FleetLongRuns _longRuns;
    private readonly ITimer? _timer;

    internal sealed record AgentReply(string Action, string? Note, DateTimeOffset At, string? By);

    internal sealed class Episode
    {
        public required string Key { get; init; }
        public required string Incident { get; init; }
        public required string Machine { get; init; }
        public string? RunId { get; init; }          // null: the machine's unattributed load
        public FleetAllocationWire? Run { get; set; } // as last listed: whose it is decides who may answer
        public string? Name { get; init; }
        public string? Queue { get; init; }
        public int? Pid { get; set; }
        public bool Hold { get; init; }              // the booking judged is a hold (its work runs nested under it)
        public bool Service { get; init; }           // booked as a service (it skipped the queue): held to OveruseRule.ServiceThreshold
        public DateTimeOffset? OverSince { get; set; } // since when it has been over without a break
        public bool Flagged { get; set; }            // on the state review's list already
        public bool LoadMeasured { get; set; } = true; // tman measures the host's load, so it charges what the run uses
        public double Booked { get; init; }
        public long? BookedMemMb { get; init; }
        public double Threshold { get; init; }
        public double Measured { get; set; }
        public long? MemMb { get; set; }
        public bool CoresOver { get; set; }
        public bool MemOver { get; set; }
        /// <summary>Why somebody has to step in, as of the latest reading (<see cref="OveruseRule.NeedOf"/>); null while nobody does.</summary>
        public string? Need { get; set; }
        /// <summary>That condition with its numbers, for whoever is asked.</summary>
        public string? NeedText { get; set; }
        /// <summary>Since when somebody has had to, without a break. A break starts the agent's time to answer again.</summary>
        public DateTimeOffset? NeedSince { get; set; }
        public DateTimeOffset? SevereSince { get; set; }
        public bool Severe => Need == OveruseRule.OomRisk;
        /// <summary>The waiting runs its excess keeps out: since when, and whether the latest reading missed one.</summary>
        public Dictionary<string, (DateTimeOffset Since, bool Missed)> KeptOut { get; } = new(StringComparer.Ordinal);
        public long? AdmittedAt { get; init; }
        /// <summary>The most tman runs seen nested in it at once (their use is counted as its own).</summary>
        public int Nested { get; set; }
        public required DateTimeOffset Since { get; init; }
        public string? Owner { get; set; }           // a terminal of this daemon
        public string? RemoteHost { get; set; }      // or one on another host: RemoteHost/RemoteOwner
        public string? RemoteOwner { get; set; }
        public string OwnerHow { get; set; } = "none";
        public string? OwnerName { get; set; }
        public bool Traced { get; set; }
        public bool Told { get; set; }
        public DateTimeOffset? ToldAt { get; set; }
        public bool NudgePending { get; set; }
        public bool Typed { get; set; }
        public AgentReply? Reply { get; set; }
        public string? QuestionId { get; set; }
        public string? QuestionOwner { get; set; }
        public bool Asked { get; set; }
        public string? Escalated { get; set; }       // why the user was asked
        public string? Recommended { get; set; }
        public string? Decision { get; set; }        // cancel | leave | raise
        public bool Busy { get; set; }              // an action is in flight
        public bool CapsScanned { get; set; }
        public string? CapsRoot { get; set; }        // the run's project on its machine, as fleet-caps scanned it
        public IReadOnlyList<string> CapFindings { get; set; } = [];
        /// <summary>BeagleTerm decided without asking (<see cref="AutoHandlingOf"/>): raised, or left running and watched.</summary>
        public bool Auto { get; set; }
        public bool Watching { get; set; }
        /// <summary>Room on the machine for its raise, as of the latest reading (<see cref="OveruseRule.HasRoom"/>).</summary>
        public bool Room { get; set; }

        public bool HasAgent => Owner is not null || RemoteOwner is not null;
        public string? OwnerAddress => RemoteOwner is { } r ? RemoteHost + "/" + r : Owner;

        public string Stage => Decision switch
        {
            CancelChoice => "cancelling",
            LeaveChoice => "left",
            RaiseChoice => "raised",
            _ => Asked ? "asked" : Reply is not null ? "replied" : Told ? "told" : Watching ? "watching" : "started",
        };

        public List<string> Reasons
        {
            get
            {
                var r = new List<string>();
                if (RunId is null || CoresOver || !MemOver) r.Add("cores");
                if (MemOver) r.Add("memory");
                return r;
            }
        }
    }

    public FleetOveruse(IFleetOveruseHost host, TimeProvider? time = null, bool startTimer = true)
    {
        _host = host;
        _time = time ?? TimeProvider.System;
        _longRuns = new FleetLongRuns(host);
        if (startTimer) _timer = _time.CreateTimer(_ => _ = SafeTickAsync(), null, TickEvery, TickEvery);
    }

    private async Task SafeTickAsync()
    {
        try { await TickAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"fleet.overuse: tick failed: {ex.GetType().Name}"); }
    }

    /// <summary>Readings in a row that must agree on a new size before a booking follows the excess to it.</summary>
    internal const int ResizeAfter = 3;
    /// <summary>A booking's memory is resized only past this much difference (cores change in whole cores).</summary>
    internal const long ResizeMemStepMb = 512;
    /// <summary>How long a machine may stay unreachable before its bookings are given up here (the sweep ends them once it answers).</summary>
    internal static readonly TimeSpan UnreachableGrace = TimeSpan.FromMinutes(3);
    /// <summary>How long a placed hold may be missing from the snapshot (the next poll) before it is taken as gone.</summary>
    internal static readonly TimeSpan SnapshotLag = TimeSpan.FromMinutes(3);
    /// <summary>The wait before a failed release is tried again.</summary>
    internal static readonly TimeSpan ReleaseRetry = TimeSpan.FromSeconds(30);
    /// <summary>The label that names a booking's incident; <see cref="OwnerLabel"/> names the daemon that placed it.</summary>
    internal const string IncidentLabel = "overuse";
    internal const string OwnerLabel = "overuse-by";

    /// <summary>
    /// The extra booking one over-use incident placed: the tman hold's id, its size, and the streak that decides a
    /// resize. It belongs to the incident's run, not to its episode — the episode ending is what ends it.
    /// </summary>
    internal sealed class Booking
    {
        public required string Key { get; init; }
        public required string Incident { get; init; }
        public required string Machine { get; init; }
        public required string RunId { get; init; }
        public string? Queue { get; init; }
        public int Pid { get; init; }
        public string? HoldId { get; set; }
        public bool Placing { get; set; } = true;
        public double Cores { get; set; }
        public long MemMb { get; set; }
        public DateTimeOffset PlacedAt { get; set; }
        public DateTimeOffset? CountedAt { get; set; }
        public (int Cores, long MemMb)? Pending { get; set; }
        public int Streak { get; set; }
        public DateTimeOffset? UnreachableSince { get; set; }
        public string? ReleaseWhy { get; set; }
        public DateTimeOffset? RetryAt { get; set; }
    }

    /// <summary>Test seam: the bookings placed and not yet ended.</summary>
    internal IReadOnlyList<Booking> Bookings { get { lock (_gate) return _bookings.Values.ToList(); } }

    /// <summary>Test seam: the open episodes.</summary>
    internal IReadOnlyList<Episode> Episodes { get { lock (_gate) return _episodes.Values.ToList(); } }

    // ---- the tick -----------------------------------------------------------------------------------

    /// <summary>Reads the snapshot, updates the meters and episodes, and takes each episode's next step.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        if (!await _ticking.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            var snap = _host.Snapshot();
            lock (_gate) _localMachine = LocalMachineOf(snap) ?? _localMachine;
            var now = _time.GetUtcNow();
            var started = new List<Episode>();
            var ended = new List<Episode>();
            var wake = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var resolve = new Dictionary<string, List<FleetAllocationWire>>(StringComparer.OrdinalIgnoreCase);
            var exitedServices = new List<ServiceSeen>();
            lock (_gate) Observe(snap, now, started, ended, wake, resolve, exitedServices);
            foreach (var m in wake) _host.Wake(m);
            foreach (var (machine, runs) in resolve) await ResolveAsync(snap, machine, runs, ct).ConfigureAwait(false);
            foreach (var ep in ended) End(ep);
            foreach (var ep in started) Begin(ep, snap);
            foreach (var svc in TakesUp ? exitedServices : []) await FlagBuildShapedAsync(svc, snap, now, ct).ConfigureAwait(false);
            List<Episode> open;
            lock (_gate) open = _episodes.Values.ToList();
            foreach (var ep in open) await AdvanceAsync(ep, snap, now, ct).ConfigureAwait(false);
            await ManageBookingsAsync(snap, now, ct).ConfigureAwait(false);
            if (TakesUp) await _longRuns.TickAsync(snap, now, ct).ConfigureAwait(false);
        }
        finally { _ticking.Release(); }
    }

    // Under _gate.
    private void Observe(FleetSnapshotWire snap, DateTimeOffset now, List<Episode> started, List<Episode> ended, HashSet<string> wake,
        Dictionary<string, List<FleetAllocationWire>> resolve, List<ServiceSeen> exitedServices)
    {
        var takesUp = TakesUp;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var machine in snap.Machines)
        {
            // A machine that did not answer says nothing about its runs: keep what is known.
            if (machine.State != "ok" || machine.PolledAt is not { } polledMs)
            {
                foreach (var k in _meters.Keys.Concat(_services.Keys).Where(k => k.StartsWith(machine.Name + "/", StringComparison.OrdinalIgnoreCase)
                    || k == "machine:" + machine.Name)) seen.Add(k);
                continue;
            }
            var at = DateTimeOffset.FromUnixTimeMilliseconds(polledMs);
            var suspect = false;
            var slow = _slowSince.GetValueOrDefault(machine.Name);
            _slowSince[machine.Name] = slow = (machine.Pressure is { Memory: true } ? slow.Memory ?? at : null, machine.Pressure is { Cpu: true } ? slow.Cpu ?? at : null);
            var available = OveruseRule.AvailableMb(machine);
            var onMachine = snap.Allocations.Where(a => a.Source == "tman" && string.Equals(a.Machine, machine.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            // The nesting the process tree shows, as far as it has been read (ResolveAsync).
            var enclosedBy = new Dictionary<string, string>(StringComparer.Ordinal);
            var unread = new List<FleetAllocationWire>();
            foreach (var a in onMachine.Where(a => a.State is "running" or "held"))
            {
                var rk = machine.Name + "/" + a.Id;
                listed.Add(rk);
                if (!_enclosure.TryGetValue(rk, out var enc)) { if (OveruseRule.StartPid(a) is not null) unread.Add(a); }
                else if (enc.Length > 0) enclosedBy[a.TmanId ?? a.Id] = enc;
            }
            var judged = new List<Episode>();
            foreach (var subject in OveruseRule.Subjects(onMachine, enclosedBy))
            {
                var run = subject.Run;
                var key = machine.Name + "/" + run.Id;
                seen.Add(key);
                var meter = _meters.TryGetValue(key, out var mt) ? mt : _meters[key] = new OveruseMeter();
                var booked = run.Cores ?? 0;
                var threshold = run.Service ? OveruseRule.ServiceThreshold(booked) : OveruseRule.Threshold(booked);
                if (run.Service) NoteService(key, machine.Name, run, subject, at);
                _episodes.TryGetValue(key, out var ep);
                var fresh = meter.LastAt is not { } seenAt || at > seenAt;
                var change = meter.Observe(at, subject.CpuSeconds, subject.CurrentCores, threshold, ep is not null,
                    subject.CurrentMemMb, run.Service ? OveruseRule.ServiceMemThreshold(run.MemMb) : OveruseRule.MemThreshold(run.MemMb),
                    spike: OveruseRule.RisksOom(subject.CurrentMemMb, run.MemMb, machine.Capacity?.MemMb, available));
                // A suspect is worth the read; until it is done no run here starts an incident: judging one before
                // knowing whose tree it runs in is how a wrapper was asked about its child's cores.
                if (takesUp && meter.Suspect && unread.Count > 0) resolve[machine.Name] = unread;
                if (change == OveruseMeter.Change.Start && (unread.Count > 0 || !takesUp)) change = OveruseMeter.Change.None;
                if (change == OveruseMeter.Change.Start)
                {
                    ep = new Episode
                    {
                        Key = key, Incident = NewIncident(), Machine = machine.Name, RunId = run.Id, Name = run.Name ?? run.Program ?? run.Id,
                        Queue = run.Queue, Booked = booked, BookedMemMb = run.MemMb, Threshold = threshold, Since = now,
                        AdmittedAt = run.AdmittedAt, Nested = subject.Nested, Hold = run.Hold, Service = run.Service,
                    };
                    _episodes[key] = ep;
                    started.Add(ep);
                }
                else if (change == OveruseMeter.Change.End && ep is not null)
                {
                    _episodes.Remove(key);
                    ended.Add(ep);
                    ep = null;
                }
                if (ep is not null)
                {
                    ep.Run = run;
                    ep.Measured = meter.Measured ?? ep.Measured;
                    ep.MemMb = meter.MemMb ?? ep.MemMb;
                    ep.OverSince = meter.OverSince;
                    if (meter.CoresOver || meter.MemOver) (ep.CoresOver, ep.MemOver) = (meter.CoresOver, meter.MemOver);
                    ep.Pid = run.Pid ?? ep.Pid;
                    ep.LoadMeasured = machine.Queues.Any(q => q.Unattributed is not null);
                    ep.Nested = Math.Max(ep.Nested, subject.Nested);
                    if (fresh) judged.Add(ep);
                    var raise = RaiseTo(ep);
                    ep.Room = OveruseRule.HasRoom(machine, run.Queue, raise.Cores, raise.MemMb);
                }
                suspect |= takesUp && meter.Suspect || _episodes.ContainsKey(key);
            }

            JudgeNeeds(machine, onMachine, judged, at, slow, available);

            // Load nobody booked, machine-wide.
            if (OveruseRule.MachineUnattributed(machine) is { } un)
            {
                var key = "machine:" + machine.Name;
                seen.Add(key);
                var meter = _meters.TryGetValue(key, out var mt) ? mt : _meters[key] = new OveruseMeter();
                var threshold = OveruseRule.UnattributedThreshold(machine.Capacity?.Cores);
                _episodes.TryGetValue(key, out var ep);
                var change = meter.Observe(at, null, un.Cores, threshold, ep is not null);
                if (ep is not null && meter.Measured is { } m) ep.Measured = m;
                if (takesUp && change == OveruseMeter.Change.Start)
                {
                    ep = new Episode { Key = key, Incident = NewIncident(), Machine = machine.Name, Threshold = threshold, Measured = meter.Measured ?? 0, Since = now };
                    _episodes[key] = ep;
                    started.Add(ep);
                }
                else if (change == OveruseMeter.Change.End && ep is not null)
                {
                    _episodes.Remove(key);
                    ended.Add(ep);
                }
                suspect |= takesUp && meter.Suspect || _episodes.ContainsKey(key);
            }
            if (suspect && now - at >= SuspectPollEvery) wake.Add(machine.Name);
        }
        // A run tman no longer lists (it exited, or was cancelled) ends its episode; its meter goes.
        foreach (var key in _meters.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _meters.Remove(key);
            if (_episodes.Remove(key, out var ep)) ended.Add(ep);
        }
        // A service a machine that answered no longer lists has ended: one that lived minutes and did a build's work is flagged.
        foreach (var (key, svc) in _services.Where(kv => !seen.Contains(kv.Key)).ToList())
        {
            _services.Remove(key);
            // One already flagged for its use was told then; its end is the same story.
            if (OveruseRule.BuildShapedService(svc.LastAt - svc.FirstAt, svc.CpuSeconds)
                && !_serviceFlags.Any(f => f.RunId == svc.Run.Id && string.Equals(f.Machine, svc.Machine, StringComparison.OrdinalIgnoreCase)))
                exitedServices.Add(svc);
        }
        // Whose tree a run is in goes with the run; an unreachable machine's are kept, as its meters are.
        var answered = snap.Machines.Where(m => m.State == "ok" && m.PolledAt is not null).Select(m => m.Name + "/").ToList();
        foreach (var key in _enclosure.Keys.Where(k => !listed.Contains(k) && answered.Any(m => k.StartsWith(m, StringComparison.OrdinalIgnoreCase))).ToList())
            _enclosure.Remove(key);
        foreach (var ep in ended)
        {
            _ended.Enqueue(ep);
            while (_ended.Count > EndedKept) _ended.Dequeue();
        }
    }

    /// <summary>
    /// Whether each incident on the machine needs somebody to step in, on this reading (<see cref="OveruseRule.NeedOf"/>).
    /// Under _gate. Judged after every run, because a waiter is kept out by all of the machine's excess together.
    /// </summary>
    private void JudgeNeeds(FleetMachineWire machine, List<FleetAllocationWire> onMachine, List<Episode> judged, DateTimeOffset at,
        (DateTimeOffset? Memory, DateTimeOffset? Cpu) slow, long? available)
    {
        // What a run uses past its booking is only in the queue's way where tman charges it (or a raised booking holds it).
        bool Charged(Episode e) => e.LoadMeasured || _bookings.ContainsKey(e.Key);
        double ExcessCores(Episode e) => Math.Max(0, e.Measured - e.Booked);
        long ExcessMem(Episode e) => Math.Max(0, (e.MemMb ?? 0) - (e.BookedMemMb ?? 0));
        var (cores, mem) = (judged.Where(Charged).Sum(ExcessCores), judged.Where(Charged).Sum(ExcessMem));
        foreach (var ep in judged)
        {
            var kept = new HashSet<string>(StringComparer.Ordinal);
            if (Charged(ep) && machine.Queues.FirstOrDefault(q => string.Equals(q.Name, ep.Queue ?? "default", StringComparison.Ordinal)) is { } queue)
                foreach (var w in onMachine)
                    if (w.State == "waiting" && w.TmanParentId != ep.RunId && string.Equals(w.Queue ?? "default", queue.Name, StringComparison.Ordinal)
                        && OveruseRule.KeptOut(w, queue, cores, mem, ep.CoresOver, ep.MemOver)) kept.Add(w.Id);
            // One reading that misses a waiter (the free figures move every second) does not start its wait again; two do.
            foreach (var (id, was) in ep.KeptOut.ToList())
                if (kept.Contains(id)) ep.KeptOut[id] = (was.Since, false);
                else if (was.Missed || !onMachine.Any(a => a.Id == id && a.State == "waiting")) ep.KeptOut.Remove(id);
                else ep.KeptOut[id] = (was.Since, true);
            foreach (var id in kept) ep.KeptOut.TryAdd(id, (at, false));

            TimeSpan? For(DateTimeOffset? since) => since is { } t ? at - t : null;
            var longest = ep.KeptOut.Count == 0 ? null : For(ep.KeptOut.Values.Min(v => v.Since));
            var (memSlow, cpuSlow) = (For(slow.Memory), For(slow.Cpu));
            var need = OveruseRule.NeedOf(OveruseRule.RisksOom(ep.MemMb, ep.BookedMemMb, machine.Capacity?.MemMb, available),
                memSlow, cpuSlow, longest, ep.CoresOver, ep.MemOver, ep.Service ? For(ep.OverSince) : null);
            if (need == OveruseRule.ServiceOver && !ep.Flagged)
            {
                ep.Flagged = true;
                AddServiceFlag(new FleetServiceFlagWire(OveruseRule.ServiceOverLimit, machine.Name, ep.RunId!, ep.Name, at.ToUnixTimeMilliseconds(),
                    ep.Measured, ep.MemMb, null, null, ep.Incident));
            }
            if (need is not null && need != ep.Need) ServerLog.Log($"fleet.overuse: {ep.Incident} {machine.Name}/{ep.RunId} needs somebody: {need}");
            if (need is not null && ep.Need is null)
            {
                ep.NeedSince = at;
                // It harms something again, long after its agent was told of the last time: that is news, and the agent's first.
                if (ep.Told && ep.Reply is null && ep.ToldAt is { } told && at - told >= EscalateAfter)
                    (ep.Told, ep.ToldAt, ep.Typed, ep.NudgePending) = (false, null, false, false);
            }
            ep.SevereSince = need == OveruseRule.OomRisk ? ep.SevereSince ?? at : null;
            ep.Need = need;
            ep.NeedText = need switch
            {
                OveruseRule.OomRisk => available is { } left
                    ? $"{machine.Name} is close to running out of memory: {Mem(left)} of {Mem(machine.Capacity?.MemMb)} left, with this run at {Mem(ep.MemMb)}"
                    : $"{machine.Name} may run out of memory: this run holds {Mem(ep.MemMb)} of its {Mem(machine.Capacity?.MemMb)}",
                OveruseRule.Slowed => ep.MemOver && memSlow >= OveruseRule.SlowedFor
                    ? $"{machine.Name} is slowed: jobs there have been losing time waiting for memory for {MinutesOf(memSlow!.Value)}"
                    : $"{machine.Name} is slowed: more threads than its CPUs can run have been queued for {MinutesOf(cpuSlow!.Value)}",
                OveruseRule.Waiting => $"other work waits because of it: {ep.KeptOut.Count} run{(ep.KeptOut.Count == 1 ? "" : "s")} on {machine.Name} kept out, the longest for {MinutesOf(longest!.Value)}",
                OveruseRule.ServiceOver => $"it was booked as a service (tman run --service, which skips the queue) and has used more than a service may "
                    + $"({Cores(OveruseRule.ServiceThreshold(ep.Booked))} cores / {Mem((long)OveruseRule.ServiceMemThreshold(ep.BookedMemMb))}) for {MinutesOf(For(ep.OverSince)!.Value)}",
                _ => null,
            };
        }
    }

    // Under _gate.
    private void NoteService(string key, string machine, FleetAllocationWire run, OveruseSubject subject, DateTimeOffset at)
    {
        var first = _services.TryGetValue(key, out var was) ? was.FirstAt
            : run.AdmittedAt is { } a ? DateTimeOffset.FromUnixTimeMilliseconds(a) : at;
        _services[key] = new ServiceSeen(key, machine, run, first, at, subject.CpuSeconds ?? was?.CpuSeconds);
    }

    /// <summary>
    /// Puts a leftover process nobody could be proven to own on the state review's list. The leftover watch says each one twice a day while it runs, and
    /// leaves it running: what is wrong is that a server of this computer lost track of a terminal.
    /// </summary>
    internal void FlagUnproven(int pid, string name, string reason) => FlagUnproven(OveruseRule.UnprovenProcess, $"pid {pid}", name, reason);

    /// <summary>The same for something on the disk, by its path.</summary>
    internal void FlagUnprovenLeftover(string path, string reason) => FlagUnproven(OveruseRule.UnprovenLeftover, path, Path.GetFileName(path), reason);

    private void FlagUnproven(string kind, string id, string name, string reason)
    {
        lock (_gate)
        {
            _serviceFlags.RemoveAll(f => f.Kind == kind && f.RunId == id); // said again while it is there
            AddServiceFlag(new FleetServiceFlagWire(kind, _localMachine ?? Environment.MachineName, id, name,
                _time.GetUtcNow().ToUnixTimeMilliseconds(), null, null, null, null, null, reason));
        }
    }

    // Under _gate.
    private void AddServiceFlag(FleetServiceFlagWire flag)
    {
        _serviceFlags.Add(flag);
        var oldest = (_time.GetUtcNow() - ServiceFlagsFor).ToUnixTimeMilliseconds();
        _serviceFlags.RemoveAll(f => f.At < oldest);
        if (_serviceFlags.Count > ServiceFlagsKept) _serviceFlags.RemoveRange(0, _serviceFlags.Count - ServiceFlagsKept);
        ServerLog.Log($"fleet.overuse: {flag.Machine}/{flag.RunId} ({flag.Name}) flagged: {flag.Kind}");
    }

    /// <summary>
    /// A service that ended within minutes having done a build's work: on the state review's list, announced, and its agent told
    /// once (its mailbox; there is nothing left to stop, so nobody is asked).
    /// </summary>
    private async Task FlagBuildShapedAsync(ServiceSeen svc, FleetSnapshotWire snap, DateTimeOffset now, CancellationToken ct)
    {
        var life = svc.LastAt - svc.FirstAt;
        var run = svc.Run;
        var name = run.Name ?? run.Program ?? run.Id;
        // Only a service that finished by itself: one its owner stopped (a dev server killed after the tests it served) or
        // tman ended did not "exit on its own", and is not told it ran a build.
        TmanRunRecord? end;
        try { end = await _host.EndOfAsync(svc.Machine, run.TmanId ?? run.Id, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { end = null; }
        if (!OveruseRule.EndedOnItsOwn(end))
        {
            ServerLog.Log($"fleet.overuse: service {svc.Machine}/{run.Id} ({name}) ended after {(long)life.TotalSeconds}s, "
                + (end is null ? "and how it ended could not be read: not flagged" : "stopped, not exited on its own: not flagged"));
            return;
        }
        var (owner, how) = ResolveOwner(run, snap.Agents, LocalMachineOf(snap), pid => _host.ActivityOf(pid) is not null);
        lock (_gate)
            AddServiceFlag(new FleetServiceFlagWire(OveruseRule.ServiceBuildShaped, svc.Machine, run.Id, name, now.ToUnixTimeMilliseconds(),
                null, null, svc.CpuSeconds, (long)life.TotalSeconds, null));
        if (owner is not null) owner = _host.AgentOver(owner);
        var told = owner is not null
            && await _host.SendAsync(owner, ServiceBuildNote(svc.Machine, run.Id, name, life, svc.CpuSeconds ?? 0), typed: false, ct).ConfigureAwait(false);
        _host.Emit(EventType, owner, new
        {
            state = "service-flagged",
            kind = OveruseRule.ServiceBuildShaped,
            machine = svc.Machine,
            runId = run.Id,
            name,
            lifeSeconds = (long)life.TotalSeconds,
            cpuSeconds = svc.CpuSeconds,
            owner,
            ownerHow = how,
            told,
        });
    }

    internal static string ServiceBuildNote(string machine, string runId, string name, TimeSpan life, double cpuSeconds) =>
        $"BeagleTerm: your tman run '{name}' ({runId}) on {machine} was booked as a service (tman run --service, op start --service, "
        + $"a serve entry or an add-on), which skips the queue, and it exited on its own after {MinutesOf(life)} having used {cpuSeconds:0} cpu-seconds: "
        + "that is a build or a test, not a service. A service is for what runs and waits (a server, a watcher). Run builds and tests "
        + "without --service (fleet-run, or bctl op start without it) so they queue for their room. If it was a server that crashed, "
        + "this is its crash. It is on the fleet state review's list.";

    /// <summary>How many runs' ancestry one read asks for.</summary>
    internal const int MaxAncestryReads = 64;

    /// <summary>
    /// Reads which run's tree each of <paramref name="runs"/> was started in (one read of the machine's process table)
    /// and remembers it for the run's life. A machine that cannot be read records "none" for each, and the check goes
    /// on with tman's own nesting alone, as before.
    /// </summary>
    private async Task ResolveAsync(FleetSnapshotWire snap, string machine, List<FleetAllocationWire> runs, CancellationToken ct)
    {
        var batch = runs.Take(MaxAncestryReads).ToList();
        var pids = batch.Select(r => OveruseRule.StartPid(r)!.Value).Distinct().ToList();
        IReadOnlyDictionary<int, IReadOnlyList<int>>? ancestors = null;
        try { ancestors = await _host.AncestorsAsync(machine, pids, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { ServerLog.Log($"fleet.overuse: ancestry read on {machine} failed: {ex.GetType().Name}"); }
        // Every run listed there may be the one whose tree holds it, not only the unread ones.
        var all = snap.Allocations.Where(a => a.Source == "tman" && string.Equals(a.Machine, machine, StringComparison.OrdinalIgnoreCase)).ToList();
        var found = ancestors is null ? [] : OveruseRule.Enclosures(all, ancestors);
        lock (_gate)
            foreach (var r in batch)
            {
                var enc = found.GetValueOrDefault(r.TmanId ?? r.Id) ?? "";
                _enclosure[machine + "/" + r.Id] = enc;
                if (enc.Length > 0) ServerLog.Log($"fleet.overuse: {machine}/{r.Id} ({r.Name}) runs in {machine}/{enc}'s process tree");
            }
    }

    /// <summary>An incident id. It says what a reply is about, not who may give it (<see cref="RunOf"/>).</summary>
    private static string NewIncident() => IncidentPrefix + Guid.NewGuid().ToString("N")[..12];

    private void Begin(Episode ep, FleetSnapshotWire snap)
    {
        if (ep.RunId is { } runId && FindRun(snap, ep) is { } run)
        {
            var (owner, how) = ResolveOwner(run, snap.Agents, LocalMachineOf(snap), pid => _host.ActivityOf(pid) is not null);
            // A name or a session does not say who started a run. The trace comes next.
            (owner, how) = owner is null || how is "name" or "session" ? (null, "none") : (_host.AgentOver(owner), how);
            // An operation that has ended (its agent stopped it, or it died and left the run) still says who started it.
            if (owner is null && run.Labels.TryGetValue("btproc", out var gone) && _host.AgentOver(gone) is var over && over != gone) (owner, how) = (over, "btproc");
            ep.Owner = owner;
            ep.OwnerHow = how;
            ep.OwnerName = owner is null ? null : snap.Agents.FirstOrDefault(a => a.ProcessId == owner)?.Name;
            ep.Traced = owner is not null;
        }
        else ep.Traced = true; // the machine's unattributed load: there is nobody to trace
        var what = ep.RunId is null
            ? $"{ep.Machine}: {Cores(ep.Measured)} cores busy outside any tman run (large from {Cores(ep.Threshold)})"
            : $"{ep.Machine}/{ep.RunId} ({ep.Name}) booked {Cores(ep.Booked)} cores/{Mem(ep.BookedMemMb)}, measured {Cores(ep.Measured)}/{Mem(ep.MemMb)} "
              + $"(threshold {Cores(ep.Threshold)}); owner {ep.Owner ?? "not yet"} by {ep.OwnerHow}";
        ServerLog.Log($"fleet.overuse: {ep.Incident} started {what}");
        Announce(ep, "started");
    }

    private static FleetAllocationWire? FindRun(FleetSnapshotWire snap, Episode ep) =>
        snap.Allocations.FirstOrDefault(a => a.Id == ep.RunId && a.Source == "tman"
            && string.Equals(a.Machine, ep.Machine, StringComparison.OrdinalIgnoreCase));

    private void End(Episode ep)
    {
        if (ep.QuestionId is { } q && ep.QuestionOwner is { } qo && ep.Decision is null) _host.Withdraw(qo, q);
        ServerLog.Log($"fleet.overuse: {ep.Incident} ended {ep.Machine}/{ep.RunId ?? "unattributed"} after {(_time.GetUtcNow() - ep.Since).TotalMinutes:0.#}m stage={ep.Stage}");
        Announce(ep, "ended");
    }

    /// <summary>
    /// Takes the user's question down once nobody has to step in any more: it asked for help with a harm that is gone. One the
    /// agent asked for stays until the user answers it or the run is back under. If the harm returns the agent is told first again.
    /// </summary>
    private void StandDown(Episode ep)
    {
        string? question, owner;
        lock (_gate)   // an answer takes the question under the same lock: it is either decided already, or finds none
        {
            if (!ep.Asked || ep.Decision is not null || ep.RunId is null || ep.Need is not null
                || ep.Escalated == NeedsUser || ep.Reply?.Action == NeedsUser) return;
            (question, owner) = (ep.QuestionId, ep.QuestionOwner);
            (ep.Asked, ep.Escalated, ep.QuestionId, ep.QuestionOwner) = (false, null, null, null);
            // A booking raised before the user was asked still stands.
            if (ep.Auto && _bookings.ContainsKey(ep.Key)) ep.Decision = RaiseChoice;
        }
        if (question is not null && owner is not null) _host.Withdraw(owner, question);
        ServerLog.Log($"fleet.overuse: {ep.Incident} harms nothing any more: the question about {ep.Machine}/{ep.RunId} is withdrawn");
        Announce(ep, "withdrawn");
    }

    /// <summary>One episode's next step: find its agent, tell it, nudge it once it is idle, or ask the user.</summary>
    private async Task AdvanceAsync(Episode ep, FleetSnapshotWire snap, DateTimeOffset now, CancellationToken ct)
    {
        // Decided — unless BeagleTerm decided it and the user has not been asked: a raise placed without asking
        // still goes to the user when somebody has to step in or a reply asks for them (EscalationOf).
        if (ep.Busy || (ep.Decision is not null && !(ep.Auto && !ep.Asked))) return;
        ep.Busy = true;
        try
        {
            if (!ep.Traced)
            {
                ep.Traced = true;
                await TraceAsync(ep, snap, ct).ConfigureAwait(false);
            }
            if (!ep.CapsScanned && ep.RunId is { } runId && ep.HasAgent && ep.Need is not null)
            {
                // Before the note: what in the project ignores the booking, with file:line, rides in it.
                ep.CapsScanned = true;
                await ScanCapsAsync(ep, runId, ct).ConfigureAwait(false);
            }

            StandDown(ep);
            if (ep.Owner is { } owner && !ep.Asked)
            {
                var activity = _host.ActivityOf(owner);
                if (activity is null)
                {
                    // The terminal went: nobody is left to answer, so the user is asked now if it still harms anything.
                    ep.Owner = null;
                    (ep.Told, ep.ToldAt) = (false, null);
                }
                else if (!ep.Told && ep.Need is not null)
                {
                    ep.Told = true;
                    ep.ToldAt = now;
                    if (activity == ActivityClassifier.Idle && await _host.SendAsync(owner, AgentNote(ep, now), typed: true, ct).ConfigureAwait(false))
                    {
                        ep.Typed = true;
                        Announce(ep, "told", new { mode = "typed" });
                    }
                    else
                    {
                        // Busy (or a prompt is up, or the line was refused): the whole note in its mailbox, and
                        // one typed line the moment it is idle — never in the middle of its turn.
                        var mailed = await _host.SendAsync(owner, AgentNote(ep, now), typed: false, ct).ConfigureAwait(false);
                        ep.NudgePending = true;
                        Announce(ep, "told", new { mode = mailed ? "mailbox" : "pending" });
                    }
                    return;
                }
                else if (ep.NudgePending && !ep.Typed && ep.Reply is null && activity == ActivityClassifier.Idle)
                {
                    if (await _host.SendAsync(owner, Nudge(ep, now), typed: true, ct).ConfigureAwait(false))
                    {
                        ep.NudgePending = false;
                        ep.Typed = true;
                        Announce(ep, "nudged", new { mode = "typed" });
                    }
                }
            }
            else if (ep.RemoteOwner is { } remote && !ep.Told && !ep.Asked && ep.Need is not null)
            {
                ep.Told = true;
                ep.ToldAt = now;
                if (await _host.SendRemoteAsync(ep.RemoteHost!, remote, AgentNote(ep, now), ct).ConfigureAwait(false) == true)
                {
                    Announce(ep, "told", new { mode = "mailbox", host = ep.RemoteHost });
                    return;
                }
                else
                {
                    // The window could not reach its host: nobody can be told.
                    ServerLog.Log($"fleet.overuse: {ep.Incident} could not reach {ep.OwnerAddress}");
                    ep.RemoteOwner = ep.RemoteHost = null;
                    (ep.Told, ep.ToldAt) = (false, null);
                }
            }
            // Decided and marked under the lock Reply takes: an agent's answer is either seen by the decision (and a
            // handled incident is not escalated) or answered "asked". Read outside it, a "finishing" that landed
            // between the decision and the mark was told it stood the escalation down while the user was asked
            // anyway, with a note saying the agent had not answered.
            string? why = null;
            lock (_gate)
            {
                if (!ep.Asked && EscalationOf(ep, now) is { } escalation)
                {
                    why = escalation;
                    ep.Asked = true; // once per harm, whether or not the window takes the question
                    ep.Decision = null; // a booking raised automatically stays (and keeps following the excess); the rest is the user's
                }
            }
            if (why is not null)
            {
#if STATEWALK_SEAMS
                StatewalkSeams.At("fleet.overuse.escalating");
#endif
                Ask(ep, snap, now, why);
            }
            else if (!ep.Asked && ep.Decision is null && AutoHandlingOf(ep) is { } auto) await HandleAsync(ep, auto).ConfigureAwait(false);
        }
        finally { ep.Busy = false; }
    }

    /// <summary>
    /// What BeagleTerm does on its own, or null while somebody else decides: the run is over its booking and harms nothing
    /// (<see cref="Episode.Need"/> is null), so nobody is messaged. One whose agent was told before it stopped harming stays the agent's.
    /// <list type="bullet">
    /// <item><c>raise</c>: where a raised booking adds anything (<see cref="CanTopUp"/>) and the machine has room for it
    /// (<see cref="Episode.Room"/>), it is placed — what the user answered nearly every time they were asked — and
    /// then follows the excess and ends with it like any raise.</item>
    /// <item><c>leave</c>: otherwise it is left running and watched. For an ordinary run there is nothing to book: tman
    /// already charges it what its tree uses. A hold whose raise has no room yet is raised once there is.</item>
    /// </list>
    /// Load nobody booked has nothing to decide.
    /// </summary>
    internal static string? AutoHandlingOf(Episode ep) =>
        ep.RunId is null || ep.Need is not null || ep.Told || !ep.Traced ? null
        : CanTopUp(ep) && ep.Room && !ep.HasAgent ? RaiseChoice
        : ep.Watching ? null
        : LeaveChoice;

    private async Task HandleAsync(Episode ep, string auto)
    {
        ep.Auto = true;
        if (auto == RaiseChoice)
        {
            ep.Decision = RaiseChoice;
            ServerLog.Log($"fleet.overuse: {ep.Incident} room on {ep.Machine} and nobody to tell: raising {ep.Machine}/{ep.RunId}'s booking without asking");
            await RaiseAsync(ep).ConfigureAwait(false);
            return;
        }
        ep.Watching = true;
        var why = CanTopUp(ep) ? "no room to raise its booking into yet" : "tman already charges it what it uses";
        ServerLog.Log($"fleet.overuse: {ep.Incident} harms nothing: {ep.Machine}/{ep.RunId} left running and watched ({why})");
        Announce(ep, "watching", new { auto = true, why });
    }

    /// <summary>
    /// Why the user must be asked now, or null. Only while somebody has to step in (<see cref="Episode.Need"/>), and only when the
    /// agent that started the run cannot or does not: there is none to tell; it did not answer within
    /// <see cref="EscalateAfter"/>; it said "killed" and the run is still there as long after saying so; or the incident is
    /// severe and still is <see cref="SevereEscalateAfter"/> after it was told, whatever it answered. Any other answer (finishing,
    /// fixed for future runs, restarting) is the agent handling it. An agent that asks for the user gets them in any case.
    /// <para>
    /// A reply counts the same whoever sent it: an incident nobody was told about (watched, or raised without
    /// asking) can still be answered — its id is on the run in the Fleet panel and in its events — and a
    /// needs-user, or a killed that does not happen, reaches the user exactly as for a told agent. Only the
    /// silence rule (no-reply) needs a told agent: nobody else is expected to answer.
    /// </para>
    /// </summary>
    internal static string? EscalationOf(Episode ep, DateTimeOffset now)
    {
        if (ep.RunId is null) return null;   // load nobody booked: nobody to ask, nothing to decide
        if (ep.Reply?.Action == NeedsUser) return "needs-user";
        if (ep.Need is null) return null;
        if (!ep.HasAgent && ep.Reply is null) return ep.Traced ? "no-agent" : null;   // a trace may yet find its agent
        if (ep.SevereSince is { } severe && now - Later(severe, ep.ToldAt) >= SevereEscalateAfter) return OveruseRule.OomRisk;
        if (ep.Reply is { Action: Killed } killed) return now - Later(killed.At, ep.NeedSince) >= EscalateAfter ? "not-killed" : null;
        if (ep.Reply is not null) return null;
        return ep.ToldAt is { } told && now - told >= EscalateAfter ? "no-reply" : null;
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset? b) => b is { } t && t > a ? t : a;

    /// <summary>
    /// The run's agent when its labels did not name a terminal here: the origin the snapshot already traced
    /// (FleetOrigins), else core's provenance asked now — a terminal of this daemon, or one on another host the
    /// window reaches.
    /// </summary>
    private async Task TraceAsync(Episode ep, FleetSnapshotWire snap, CancellationToken ct)
    {
        if (await TraceRunAsync(_host, ep.Machine, ep.RunId, FindRun(snap, ep)?.Origin, ct).ConfigureAwait(false) is not { } trace) return;
        if (trace.Local) ep.Owner = _host.AgentOver(trace.ProcessId);
        else (ep.RemoteHost, ep.RemoteOwner) = (trace.HostKey, trace.ProcessId);
        ep.OwnerHow = trace.How;
        ep.OwnerName = trace.Local && ep.Owner != trace.ProcessId ? snap.Agents.FirstOrDefault(a => a.ProcessId == ep.Owner)?.Name : trace.Name;
        ServerLog.Log($"fleet.overuse: {ep.Incident} traced to {ep.OwnerAddress} by {trace.How}");
    }

    /// <summary>Where a run came from: the origin the snapshot carries, else asked now. Null when neither says.</summary>
    internal static async Task<OveruseTrace?> TraceRunAsync(IFleetOveruseHost host, string machine, string? runId, FleetOriginWire? origin, CancellationToken ct)
    {
        if (origin is { ProcessId: { } op } && origin.Method != "unknown")
        {
            if (host.ActivityOf(op) is not null) return new(true, op, null, origin.Name ?? origin.Agent, "provenance:" + origin.Method);
            if (origin.HostKey is { } hk) return new(false, origin.AgentOver ?? op, hk, origin.Name ?? origin.Agent, "provenance:" + origin.Method);
        }
        if (origin is not null || runId is null) return null;
        try { return await host.TraceAsync(machine, runId, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"fleet.overuse: trace failed: {ex.GetType().Name}");
            return null;
        }
    }

    private async Task ScanCapsAsync(Episode ep, string runId, CancellationToken ct)
    {
        try
        {
            if (await _host.ScanCapsAsync(ep.Machine, runId, ct).ConfigureAwait(false) is not { } scan) return;
            (ep.CapsRoot, ep.CapFindings) = (scan.Root, scan.Findings);
            if (scan.Findings.Count > 0)
                ServerLog.Log($"fleet.overuse: {ep.Incident} fleet-caps found {scan.Findings.Count} uncapped setting(s) in {ep.Machine}:{scan.Root}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { ServerLog.Log($"fleet.overuse: fleet-caps scan failed: {ex.GetType().Name}"); }
    }

    private void Ask(Episode ep, FleetSnapshotWire snap, DateTimeOffset now, string why)
    {
        // Random, never a counter: a live upgrade carries a terminal's question cards to the next daemon, whose counter
        // started again at 1, so its first question replaced a carried card of the same id and a click on that card —
        // Kill included — was taken as the answer to a different incident, maybe another run. Not the incident id
        // either: that is what lets a reply through, and the card is readable by more than the agent told.
        var id = QuestionIdPrefix + Guid.NewGuid().ToString("N")[..12];
        var owner = ep.Owner ?? WindowOwner;
        ep.Escalated = why;
        OveruseQuestion question;
        {
            ep.Recommended = RecommendationOf(ep);
            var choices = new List<(string Id, string Label, string Style)>
            {
                (CancelChoice, "Kill it now", "danger"),
                (LeaveChoice, "Let it finish", "default"),
            };
            if (CanTopUp(ep)) choices.Add((RaiseChoice, $"Raise its booking to {RaiseTo(ep).Cores} cores" + (RaiseTo(ep).MemMb is { } rm ? $" / {Mem(rm)}" : ""), "default"));
            question = new OveruseQuestion(id, owner, $"A run is using more than it booked on {ep.Machine}",
                UserNote(ep, snap, now),
                choices.Select(c => c.Id == ep.Recommended
                    ? new OveruseChoice(c.Id, c.Label + " (recommended)", "primary")
                    : new OveruseChoice(c.Id, c.Label, c.Style)).ToList());
        }
        ep.Asked = true; // once per harm, whether or not the window took it
        // Answerable before it is visible: posting the question broadcasts it at once, and an answer that came
        // back before these were set matched no incident and was refused.
        lock (_gate) (ep.QuestionId, ep.QuestionOwner) = (id, owner);
        if (!_host.Ask(question))
        {
            lock (_gate) (ep.QuestionId, ep.QuestionOwner) = (null, null);
            ServerLog.Log($"fleet.overuse: {ep.Incident} could not ask about {ep.Machine}/{ep.RunId ?? "unattributed"} (surface refused)");
            return;
        }
#if STATEWALK_SEAMS
        StatewalkSeams.At("fleet.overuse.asked");
#endif
        ServerLog.Log($"fleet.overuse: {ep.Incident} asked {id} about {ep.Machine}/{ep.RunId ?? "unattributed"} on {owner} ({why})");
        Announce(ep, "asked", new { why, recommended = ep.Recommended });
    }

    /// <summary>
    /// The choice the question recommends: kill a severe run (it is hurting the machine now); let a run finish
    /// that its agent says is finishing or fixed for next time; otherwise raise its booking to what it uses, so the
    /// queue stops admitting work into room it does not have — when that can be done (its process is known),
    /// else kill it.
    /// </summary>
    internal static string RecommendationOf(Episode ep) =>
        ep.Severe ? CancelChoice
        : ep.Reply?.Action is Finishing or FixedFuture or Restarting ? LeaveChoice
        : CanTopUp(ep) && ep.Need != OveruseRule.Waiting ? RaiseChoice   // a larger booking lets nobody in
        : CancelChoice;

    /// <summary>A raised booking is offered only when the run's process is known and tman does not already charge its use (<see cref="OveruseRule.TopUpNeeded"/>).</summary>
    internal static bool CanTopUp(Episode ep) => ep.Pid is not null && ep.RunId is not null && OveruseRule.TopUpNeeded(ep.Hold, ep.LoadMeasured);

    /// <summary>What a raised booking adds: the cores it uses over its booking (rounded up), and the memory likewise.</summary>
    internal static (int Cores, long? MemMb) RaiseTo(Episode ep)
    {
        var cores = Math.Max(1, (int)Math.Ceiling(ep.Measured - ep.Booked));
        long? mem = ep.MemMb is { } m && m > (ep.BookedMemMb ?? 0) ? (long)Math.Ceiling((m - (ep.BookedMemMb ?? 0)) / 256.0) * 256 : null;
        return (cores, mem);
    }

    /// <summary>The window answered (or dismissed: <paramref name="choice"/> null). False when it is not one of these questions.</summary>
    public bool TryAnswer(string ownerProcessId, string questionId, string? choice)
    {
        if (!questionId.StartsWith(QuestionIdPrefix, StringComparison.Ordinal)) return false;
        Episode? ep;
        lock (_gate)
        {
            ep = _episodes.Values.FirstOrDefault(e => e.QuestionId == questionId && e.QuestionOwner == ownerProcessId);
            if (ep is null || ep.Decision is not null) return false;
            if (choice is not (null or CancelChoice or LeaveChoice or RaiseChoice or OkChoice)) return false;
            if (choice is CancelChoice or RaiseChoice && ep.RunId is null) return false;
            if (choice == RaiseChoice && !CanTopUp(ep)) return false;
            ep.Decision = choice is CancelChoice or RaiseChoice ? choice : LeaveChoice;
        }
        _host.Withdraw(ownerProcessId, questionId);
        ServerLog.Log($"fleet.overuse: {ep.Incident} {questionId} answered {(choice ?? "dismissed")} for {ep.Machine}/{ep.RunId ?? "unattributed"}");
        if (ep.Decision == CancelChoice) _ = CancelAsync(ep);
        else if (ep.Decision == RaiseChoice) _ = RaiseAsync(ep);
        else Announce(ep, "left");
        return true;
    }

    private async Task CancelAsync(Episode ep)
    {
        bool ok;
        try { ok = await _host.CancelRunAsync(ep.Machine, ep.RunId!, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"fleet.overuse: cancel failed: {ex.GetType().Name}"); ok = false; }
        ServerLog.Log($"fleet.overuse: {ep.Incident} cancel of {ep.Machine}/{ep.RunId} {(ok ? "sent" : "failed")}");
        Announce(ep, ok ? "cancelled" : "cancel-failed");
    }

    private async Task RaiseAsync(Episode ep)
    {
        var (cores, mem) = RaiseTo(ep);
        var booking = new Booking
        {
            Key = ep.Key, Incident = ep.Incident, Machine = ep.Machine, RunId = ep.RunId!, Queue = ep.Queue, Pid = ep.Pid!.Value,
            Cores = cores, MemMb = mem ?? 0,
        };
        lock (_gate)
        {
            // One booking per run: the one standing is resized, never doubled.
            if (!_bookings.TryAdd(ep.Key, booking))
            {
                ServerLog.Log($"fleet.overuse: {ep.Incident} raise of {ep.Machine}/{ep.RunId} refused: it already has a booking");
                Announce(ep, "raise-failed", new { cores, memMb = mem });
                return;
            }
        }
        string? id = null;
        try { id = await _host.RaiseBookingAsync(ep.Machine, ep.Queue, ep.Pid!.Value, cores, mem ?? 0, ep.Incident, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"fleet.overuse: raise failed: {ex.GetType().Name}"); }
        lock (_gate)
        {
            if (id is null) _bookings.Remove(ep.Key);
            else (booking.HoldId, booking.Placing, booking.PlacedAt) = (id, false, _time.GetUtcNow());
        }
        ServerLog.Log($"fleet.overuse: {ep.Incident} raised {ep.Machine}/{ep.RunId} by {cores} cores/{Mem(mem)} {(id is not null ? "booked as " + id : "failed")}");
        Announce(ep, id is not null ? "raised" : "raise-failed", new { cores, memMb = mem, holdId = id });
    }

    // ---- the booking's life -------------------------------------------------------------------------

    /// <summary>
    /// What ends or resizes each standing booking, once a tick, then the sweep for any this daemon placed that nothing
    /// tracks. A booking ends when its episode does (the excess dropped under the threshold for
    /// <see cref="OveruseRule.EndAfter"/> readings in a row, or the run went), or when its run is no longer there. It follows
    /// the excess to a new size only once <see cref="ResizeAfter"/> readings in a row agree on the same one, placing the
    /// new hold before ending the old so the queue is never short. A machine that stays unreachable past
    /// <see cref="UnreachableGrace"/> is given up on here; the sweep ends the hold when it answers again.
    /// </summary>
    private async Task ManageBookingsAsync(FleetSnapshotWire snap, DateTimeOffset now, CancellationToken ct)
    {
        List<Booking> standing;
        lock (_gate) standing = _bookings.Values.Where(b => !b.Placing).ToList();
        foreach (var b in standing)
        {
            try { await ManageAsync(b, snap, now, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { ServerLog.Log($"fleet.overuse: booking {b.HoldId} step failed: {ex.GetType().Name}"); }
        }
        try { await SweepAsync(snap, now, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { ServerLog.Log($"fleet.overuse: booking sweep failed: {ex.GetType().Name}"); }
    }

    private static bool SameMachine(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private async Task ManageAsync(Booking b, FleetSnapshotWire snap, DateTimeOffset now, CancellationToken ct)
    {
        var machine = snap.Machines.FirstOrDefault(m => SameMachine(m.Name, b.Machine));
        if (machine is null || machine.State != "ok")
        {
            b.UnreachableSince ??= now;
            if (now - b.UnreachableSince.Value >= UnreachableGrace) Forget(b, "machine-unreachable");
            return;
        }
        b.UnreachableSince = null;

        var hold = snap.Allocations.FirstOrDefault(a => a.Source == "tman" && SameMachine(a.Machine, b.Machine) && (a.TmanId ?? a.Id) == b.HoldId);
        if (hold is not null && (!hold.Hold || hold.Labels.GetValueOrDefault(IncidentLabel) != b.Incident || hold.Labels.GetValueOrDefault(OwnerLabel) != _host.Owner))
        {
            Forget(b, "not-ours"); // an id that is not our hold any more is never released
            return;
        }
        if (hold is null ? now - b.PlacedAt >= SnapshotLag : hold.State is "exited")
        {
            Forget(b, "already-ended");
            return;
        }

        var run = snap.Allocations.FirstOrDefault(a => a.Source == "tman" && a.Id == b.RunId && SameMachine(a.Machine, b.Machine));
        Episode? ep;
        OveruseMeter? meter;
        lock (_gate)
        {
            _episodes.TryGetValue(b.Key, out ep);
            _meters.TryGetValue(b.Key, out meter);
        }
        if (b.ReleaseWhy is null)
        {
            if (run is null || !(run.State == "running" || (run.Hold && run.State == "held"))) b.ReleaseWhy = "run-ended";
            else if (ep is null || ep.Incident != b.Incident) b.ReleaseWhy = "excess-ended";
        }
        if (b.ReleaseWhy is not null)
        {
            if (b.RetryAt is { } at && now < at) return;
            if (await _host.ReleaseBookingAsync(b.Machine, b.HoldId!, ct).ConfigureAwait(false))
            {
                lock (_gate) { _bookings.Remove(b.Key); NoteReleased(b.Machine, b.HoldId!); }
                ServerLog.Log($"fleet.overuse: {b.Incident} released {b.Machine}/{b.HoldId} ({b.ReleaseWhy})");
                AnnounceBooking(b, "released", b.ReleaseWhy);
                _host.Wake(b.Machine);
            }
            else
            {
                b.RetryAt = now + ReleaseRetry;
                ServerLog.Log($"fleet.overuse: {b.Incident} release of {b.Machine}/{b.HoldId} failed ({b.ReleaseWhy}); will retry");
            }
            return;
        }
        await FollowExcessAsync(b, ep!, meter, ct).ConfigureAwait(false);
    }

    private async Task FollowExcessAsync(Booking b, Episode ep, OveruseMeter? meter, CancellationToken ct)
    {
        var (cores, memOpt) = RaiseTo(ep);
        var mem = memOpt ?? 0;
        if (cores == (int)b.Cores && Math.Abs(mem - b.MemMb) < ResizeMemStepMb)
        {
            b.Streak = 0;
            b.Pending = null;
            return;
        }
        // One count per reading, never per tick: the machine is polled less often than the daemon ticks.
        if (meter?.LastAt is not { } read || b.CountedAt == read) return;
        b.CountedAt = read;
        if (b.Pending == (cores, mem)) b.Streak++;
        else (b.Pending, b.Streak) = ((cores, mem), 1);
        if (b.Streak < ResizeAfter) return;

        var oldId = b.HoldId!;
        var id = await _host.RaiseBookingAsync(b.Machine, b.Queue, b.Pid, cores, mem, b.Incident, ct).ConfigureAwait(false);
        b.Streak = 0;
        b.Pending = null;
        if (id is null)
        {
            ServerLog.Log($"fleet.overuse: {b.Incident} resize of {b.Machine}/{oldId} to {cores} cores failed; keeping it");
            return;
        }
        var (was, wasMem) = (b.Cores, b.MemMb);
        (b.HoldId, b.Cores, b.MemMb, b.PlacedAt) = (id, cores, mem, _time.GetUtcNow());
        ServerLog.Log($"fleet.overuse: {b.Incident} resized {b.Machine}/{oldId} ({was} cores/{wasMem} MB) to {id} ({cores} cores/{mem} MB)");
        AnnounceBooking(b, "resized", null);
        // The old one by its own id; if tman does not answer, the sweep ends it (same incident, an id nothing tracks).
        if (await _host.ReleaseBookingAsync(b.Machine, oldId, ct).ConfigureAwait(false)) lock (_gate) NoteReleased(b.Machine, oldId);
        else ServerLog.Log($"fleet.overuse: {b.Incident} release of replaced {oldId} failed; the sweep will end it");
        _host.Wake(b.Machine);
    }

    // Under _gate.
    private void NoteReleased(string machine, string holdId)
    {
        if (_released.Count < 256) _released[holdId] = (machine, _time.GetUtcNow());
    }

    private void Forget(Booking b, string why)
    {
        lock (_gate) _bookings.Remove(b.Key);
        ServerLog.Log($"fleet.overuse: {b.Incident} no longer tracks {b.Machine}/{b.HoldId} ({why})");
        AnnounceBooking(b, "forgotten", why);
    }

    /// <summary>
    /// Ends every hold this daemon placed that nothing tracks: one left by a daemon that restarted, one a machine
    /// that was out of reach could not release, one a resize replaced. Found by its labels (the incident and this
    /// daemon's <see cref="IFleetOveruseHost.Owner"/>), released by its own id; any other hold is left alone.
    /// </summary>
    private async Task SweepAsync(FleetSnapshotWire snap, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            // A hold a fresh snapshot no longer lists is done with.
            foreach (var (id, (machine, at)) in _released.ToList())
                if (PolledAfter(snap, machine, at) && !snap.Allocations.Any(a => SameMachine(a.Machine, machine) && (a.TmanId ?? a.Id) == id))
                    _released.Remove(id);
        }
        foreach (var a in snap.Allocations)
        {
            if (a.Source != "tman" || !a.Hold || a.State == "exited") continue;
            if (!a.Labels.TryGetValue(IncidentLabel, out var incident) || !incident.StartsWith(IncidentPrefix, StringComparison.Ordinal)) continue;
            if (a.Labels.GetValueOrDefault(OwnerLabel) != _host.Owner) continue;
            if (snap.Machines.FirstOrDefault(m => SameMachine(m.Name, a.Machine)) is not { State: "ok" }) continue;
            var id = a.TmanId ?? a.Id;
            lock (_gate)
            {
                if (_bookings.Values.Any(b => SameMachine(b.Machine, a.Machine) && b.Incident == incident && (b.Placing || b.HoldId == id))) continue;
                if (_released.TryGetValue(id, out var was) && !PolledAfter(snap, was.Machine, was.At)) continue;
                if (_releaseRetry.TryGetValue(id, out var at) && now < at) continue;
            }
            var ok = await _host.ReleaseBookingAsync(a.Machine, id, ct).ConfigureAwait(false);
            lock (_gate)
            {
                if (ok) { _releaseRetry.Remove(id); NoteReleased(a.Machine, id); }
                else if (_releaseRetry.Count < 256) _releaseRetry[id] = now + ReleaseRetry;
            }
            ServerLog.Log($"fleet.overuse: {incident} sweep of {a.Machine}/{id} {(ok ? "released it" : "failed; will retry")}");
            if (ok) _host.Emit(EventType, null, new { state = "swept", incident, machine = a.Machine, holdId = id });
        }
    }

    /// <summary>Whether the machine's snapshot was polled strictly after <paramref name="at"/>.</summary>
    private static bool PolledAfter(FleetSnapshotWire snap, string machine, DateTimeOffset at) =>
        snap.Machines.FirstOrDefault(m => SameMachine(m.Name, machine))?.PolledAt is { } ms && DateTimeOffset.FromUnixTimeMilliseconds(ms) > at;

    private void AnnounceBooking(Booking b, string state, string? why) =>
        _host.Emit(EventType, null, new { state, incident = b.Incident, machine = b.Machine, runId = b.RunId, holdId = b.HoldId, cores = b.Cores, memMb = b.MemMb, why });

    // ---- the agent's answer -------------------------------------------------------------------------

    /// <summary>The outcome of <see cref="Reply"/>: accepted (and whether the incident is still open), or a refusal reason.</summary>
    internal sealed record ReplyOutcome(bool Ok, string? Reason, string? Stage = null, bool Open = false);

    /// <summary>The run an incident is about, as last listed, and what the terminal told about it is called; null for an incident nobody knows (any more).</summary>
    internal (FleetAllocationWire Run, string? OwnerName)? RunOf(string? incident)
    {
        lock (_gate)
            return _episodes.Values.Concat(_ended).FirstOrDefault(e => e.Incident == incident) is { Run: { } run } ep ? (run, ep.OwnerName) : null;
    }

    /// <summary>
    /// An agent's answer to an incident (<c>fleet.overuseReply</c>). The caller has checked that the run is the asker's
    /// (<see cref="RunOf"/>). <c>needs-user</c> puts the question to the user on the next tick; the
    /// others stand the escalation down (except a severe incident, and a "killed" that does not happen).
    /// A reply to an incident that has already ended is accepted and changes nothing.
    /// </summary>
    public ReplyOutcome Reply(string? incident, string? action, string? note, string? by)
    {
        if (string.IsNullOrEmpty(incident) || incident.Length > 64 || action is null || !Actions.Contains(action, StringComparer.Ordinal))
            return new(false, "bad-request");
        var clean = note is null ? null : new string(note.Where(c => !char.IsControl(c)).Take(MaxNoteChars).ToArray()).Trim();
        Episode? ep;
        lock (_gate)
        {
            ep = _episodes.Values.FirstOrDefault(e => e.Incident == incident);
            if (ep is null) return _ended.Any(e => e.Incident == incident) ? new(true, null, "ended", false) : new(false, "not-found");
            if (ep.RunId is null) return new(false, "not-found");
            ep.Reply = new AgentReply(action, string.IsNullOrEmpty(clean) ? null : clean, _time.GetUtcNow(), by);
            if (action == NeedsUser && ep is { Asked: true, Decision: null }) ep.Escalated = NeedsUser;   // now the agent wants the user: the question stays up (StandDown)
        }
        ServerLog.Log($"fleet.overuse: {incident} agent replied {action}{(by is null ? "" : " by " + by)}");
        Announce(ep, "replied", new { action });
        return new(true, null, ep.Stage, true);
    }

    // ---- owner -------------------------------------------------------------------------------------

    /// <summary>
    /// The terminal of THIS daemon that started a run: its <c>btproc</c> label (the terminal's
    /// <c>BEAGLE_PROCESS_ID</c>, which fleet-run stamps), else the owner the snapshot already knows (a
    /// launcher-started run, <c>btop</c>), else the agent terminal whose Claude session is the run's
    /// (<c>session</c> label, else tman's <c>agentSession</c>), else the one agent terminal whose name is the
    /// run's <c>agent</c> / <c>parent</c> label. Ambiguity is no answer; provenance is asked next.
    /// </summary>
    internal static (string? ProcessId, string How) ResolveOwner(FleetAllocationWire run, IReadOnlyList<FleetAgentWire> agents,
        string? localMachine, Func<string, bool> isLive)
    {
        if (run.Labels.TryGetValue("btproc", out var bt) && bt.Length is > 0 and <= 128 && isLive(bt)) return (bt, "btproc");
        if (run.Owner is { ProcessId: { } op } o && (localMachine is null || string.Equals(o.Host, localMachine, StringComparison.OrdinalIgnoreCase))
            && isLive(op)) return (op, "owner");
        var session = run.Labels.TryGetValue("session", out var s) && s.Length > 0 ? s : run.AgentSession;
        if (session is not null)
        {
            var bySession = agents.Where(a => a.ProcessId is not null && a.AgentSession == session && isLive(a.ProcessId))
                .Select(a => a.ProcessId!).Distinct().ToList();
            if (bySession.Count == 1) return (bySession[0], "session");
        }
        foreach (var name in new[] { run.Labels.GetValueOrDefault("agent"), run.Labels.GetValueOrDefault("parent"), run.AgentLabel, run.Parent }
                     .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var byName = agents.Where(a => a.ProcessId is not null && string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase) && isLive(a.ProcessId))
                .Select(a => a.ProcessId!).Distinct().ToList();
            if (byName.Count == 1) return (byName[0], "name");
        }
        return (null, "none");
    }

    internal static string? LocalMachineOf(FleetSnapshotWire snap) =>
        snap.Machines.FirstOrDefault(m => m.Reach == "local" && m.Surface != "wsl")?.Name ?? snap.Machines.FirstOrDefault(m => m.Reach == "local")?.Name;

    // ---- the words ---------------------------------------------------------------------------------

    /// <summary>The cores to cap a tool to: what was booked, at least one.</summary>
    internal static int CapOf(double booked) => Math.Max(1, (int)Math.Floor(booked));

    /// <summary>
    /// The note the agent gets: one paragraph (typed delivery flattens it anyway) with the incident, booked against
    /// used, the options with the exact commands, a word on whether a restart pays, and how to answer.
    /// </summary>
    internal static string AgentNote(Episode ep, DateTimeOffset now)
    {
        if (ep.Need == OveruseRule.ServiceOver)
            return $"BeagleTerm over-use incident {ep.Incident}: your tman run '{ep.Name}' ({ep.RunId}) on {ep.Machine} was booked with --service "
                + $"(op start --service, a serve entry or an add-on), which skips the queue at a floor of {ep.Booked.ToString("0.##", CultureInfo.InvariantCulture)} cores. Why this needs you: {ep.NeedText}. "
                + "A service is for what runs and waits (a server, a watcher); a build or a test must queue for its room. "
                + $"Options: (1) kill it (tman kill {ep.RunId} on {ep.Machine}, or bctl fleet cancel {ep.RunId} --machine {ep.Machine}) and run it again "
                + "without --service (fleet-run, or bctl op start without it); (2) let it finish, if it is nearly done; (3) if it really is a server that "
                + "needs this much, restart it with a floor that says so (tman run --service --cores N --mem M; an add-on's service cores=/mem=). "
                + $"Answer with: bctl fleet overuse reply {ep.Incident} --action killed|finishing|fixed-future|restarting|needs-user --note \"...\" "
                + $"(MCP: fleet_overuse_reply). With no answer in {MinutesOf(EscalateAfter)} while that lasts, the user is asked.";
        var n = CapOf(ep.Booked);
        var m = Math.Max(n + 1, (int)Math.Ceiling(ep.Measured));
        var memFix = ep.MemOver && ep.MemMb is { } used ? $" --mem {Math.Max(1, (int)Math.Ceiling(used / 1024.0 * 1.25))}G" : "";
        var ran = ep.AdmittedAt is { } a ? MinutesOf(now - DateTimeOffset.FromUnixTimeMilliseconds(a)) : null;
        var over = ep.MemOver && !ep.CoresOver
            ? $"memory {Mem(ep.MemMb)} against {Mem(ep.BookedMemMb)} booked"
            : ep.MemOver
                ? $"{Cores(ep.Measured)} cores and {Mem(ep.MemMb)} against {Cores(ep.Booked)} cores/{Mem(ep.BookedMemMb)} booked"
                : $"{Cores(ep.Measured)} cores against {Cores(ep.Booked)} booked";
        var nested = ep.Nested > 0 ? $", counting the {ep.Nested} tman run{(ep.Nested == 1 ? "" : "s")} nested in it," : "";
        return $"BeagleTerm over-use incident {ep.Incident}: your tman run '{ep.Name}' ({ep.RunId}) on {ep.Machine}{nested} has used {over} for "
            + $"{Minutes(ep, now)}. Why this needs you: {ep.NeedText ?? "it stays well over its booking"}. "
            + $"Options: (1) kill it: tman kill {ep.RunId} on {ep.Machine} (or bctl fleet cancel {ep.RunId} --machine {ep.Machine}); "
            + "(2) let it finish, if it is nearly done; "
            + $"(3) fix future runs: cap the tool to $FLEET_RUN_CORES ({n}) (dotnet -m:{n} / DOTNET_PROCESSOR_COUNT={n}, xunit maxParallelThreads={n}, "
            + $"vitest --maxWorkers={n}, jest -w {n}, cargo -j {n}, go -p {n}; a maxWorkers in the project's jest or vitest config, "
            + "such as '100%', overrides the environment: change it there or pass the flag; "
            + $"fleet-caps {ep.CapsRoot ?? "<checkout>"} lists every setting that ignores the booking and --fix caps them) "
            + $"or book what it needs (fleet-run --cores {m}{memFix}); "
            + FleetCaps.Sentence(ep.CapFindings, ep.CapsRoot)
            + $"(4) kill it and restart it fixed - worth it when most of the run is still ahead{(ran is null ? "" : $" (it has run {ran})")}. "
            + $"Answer with: bctl fleet overuse reply {ep.Incident} --action killed|finishing|fixed-future|restarting|needs-user --note \"...\" "
            + $"(MCP: fleet_overuse_reply). With no answer in {MinutesOf(ep.Severe ? SevereEscalateAfter : EscalateAfter)} while that lasts, the user is asked.";
    }

    internal static string Nudge(Episode ep, DateTimeOffset now) =>
        $"Your tman run '{ep.Name}' on {ep.Machine} is using {Cores(ep.Measured)} cores but booked {Cores(ep.Booked)} (incident {ep.Incident}); "
        + "what to do and how to answer is in your BeagleTerm mailbox (bctl msg recv).";

    internal static string UserNote(Episode ep, FleetSnapshotWire snap, DateTimeOffset now)
    {
        var used = ep.MemOver
            ? $"**{Cores(ep.Measured)} cores / {Mem(ep.MemMb)}** against **{Cores(ep.Booked)} cores / {Mem(ep.BookedMemMb)}** booked"
            : $"**{Cores(ep.Measured)} cores** against **{Cores(ep.Booked)}** booked";
        var lines = new List<string>
        {
            $"**{Md(ep.Name)}** (tman run `{Md(ep.RunId)}`) on **{Md(ep.Machine)}** has used {used} for {Minutes(ep, now)}.",
        };
        if (ep.NeedText is { } need) lines.Add($"{(ep.Severe ? "This is severe" : "Why now")}: {need}.");
        var who = Md(ep.OwnerName ?? "its agent") + (ep.RemoteOwner is not null ? $" on {Md(ep.RemoteHost)}" : "");
        lines.Add(ep.Escalated switch
        {
            "no-agent" => "Nothing traces it to a terminal BeagleTerm can reach, so no agent has been told.",
            "needs-user" => $"Its agent ({who}) was told and asks you to decide" + (ep.Reply?.Note is { } n1 ? $": “{Md(n1)}”" : "."),
            "not-killed" => $"Its agent ({who}) said it killed the run {Ago(ep.Reply!.At, now)}, but it is still running and still over.",
            "no-reply" => $"Its agent ({who}) was told {Ago(ep.ToldAt, now)} and has not answered; the run is still over.",
            _ => ep.HasAgent ? $"Its agent ({who}) has been told" + (ep.Reply is { } r ? $" and answered “{r.Action}”." : ".") : "No agent could be told.",
        });
        if (ep.CapFindings.Count > 0)
            lines.Add($"fleet-caps found {ep.CapFindings.Count}{(ep.CapFindings.Count > FleetCaps.MaxFindings ? "+" : "")} setting(s) in its project that size "
                + $"workers by the machine, first `{Md(ep.CapFindings[0].Split(':')[0])}`; its agent was told which.");
        if (Unattributed(snap, ep.Machine) is { } un && un.Cores >= OveruseRule.UnattributedThreshold(un.Capacity))
            lines.Add($"Also on {Md(ep.Machine)}: {Cores(un.Cores)} cores busy outside any tman run.");
        lines.Add(!CanTopUp(ep)
            ? "Kill it now, or let it finish."
            : $"Kill it now, let it finish, or raise its booking by what it uses over ({RaiseTo(ep).Cores} cores{(RaiseTo(ep).MemMb is { } rm ? $", {Mem(rm)}" : "")}) so the queue stops admitting work into room it does not have.");
        return string.Join("\n\n", lines);
    }

    private static (double Cores, double? Capacity)? Unattributed(FleetSnapshotWire snap, string machine)
    {
        var m = snap.Machines.FirstOrDefault(x => string.Equals(x.Name, machine, StringComparison.OrdinalIgnoreCase));
        return m is not null && OveruseRule.MachineUnattributed(m) is { } u ? (u.Cores, m.Capacity?.Cores) : null;
    }

    /// <summary>How long it has been over: the sustain window before the episode began, and the episode since.</summary>
    private static string Minutes(Episode ep, DateTimeOffset now) => MinutesOf(OveruseRule.SustainFor + (now - ep.Since));
    private static string MinutesOf(TimeSpan t) => $"{Math.Max(1, (int)Math.Round(t.TotalMinutes))} min";
    private static string Ago(DateTimeOffset? at, DateTimeOffset now) => at is { } t ? MinutesOf(now - t) + " ago" : "earlier";

    internal static string Cores(double c) => c.ToString("0.#", CultureInfo.InvariantCulture);
    internal static string Mem(long? mb) => mb is not { } m ? "?" : m >= 1024
        ? (m / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + "G" : m.ToString(CultureInfo.InvariantCulture) + "M";

    private static string Md(string? s)
    {
        var t = new string((s ?? "?").Where(c => !char.IsControl(c) && c is not ('*' or '_' or '`' or '[' or ']' or '<' or '>')).ToArray()).Trim();
        return t.Length > 80 ? t[..80] : t.Length == 0 ? "?" : t;
    }

    // ---- observability -----------------------------------------------------------------------------

    private void Announce(Episode ep, string state, object? extra = null) =>
        _host.Emit(EventType, ep.Owner, new
        {
            state,
            stage = ep.Stage,
            incident = ep.Incident,
            machine = ep.Machine,
            runId = ep.RunId,
            name = ep.Name,
            booked = ep.RunId is null ? (double?)null : ep.Booked,
            measured = ep.Measured,
            threshold = ep.Threshold,
            bookedMemMb = ep.BookedMemMb,
            memMb = ep.MemMb,
            reasons = ep.Reasons,
            severe = ep.Severe,
            need = ep.Need,
            needText = ep.NeedText,
            since = ep.Since.ToUnixTimeMilliseconds(),
            owner = ep.Owner,
            ownerAddress = ep.OwnerAddress,
            ownerHow = ep.OwnerHow,
            reply = ep.Reply?.Action,
            escalated = ep.Escalated,
            auto = ep.Auto,
            questionId = ep.QuestionId,
            capFindings = ep.CapFindings.Count,
            detail = extra,
        });

    /// <summary>The snapshot with each over-using run marked (the Fleet panel draws it).</summary>
    public FleetSnapshotWire Annotate(FleetSnapshotWire snap)
    {
        Dictionary<string, FleetOveruseWire> marks;
        List<FleetServiceFlagWire>? flags;
        lock (_gate)
        {
            var oldest = (_time.GetUtcNow() - ServiceFlagsFor).ToUnixTimeMilliseconds();
            flags = _serviceFlags.Any(f => f.At >= oldest) ? _serviceFlags.Where(f => f.At >= oldest).ToList() : null;
            if (flags is not null) snap = snap with { ServiceFlags = flags };
            if (_episodes.Count == 0) return snap;
            marks = _episodes.Values.Where(e => e.RunId is not null).ToDictionary(
                e => e.Key, e => new FleetOveruseWire(e.Since.ToUnixTimeMilliseconds(), e.Booked, e.Measured, e.Stage, e.Owner,
                    e.Incident, e.Reasons, e.BookedMemMb, e.MemMb, e.Severe, e.Reply?.Action, e.Reply?.Note, e.Escalated,
                    e.RemoteOwner is null ? null : e.OwnerAddress, e.Auto, e.Need),
                StringComparer.OrdinalIgnoreCase);
        }
        if (marks.Count == 0) return snap;
        return snap with
        {
            Allocations = snap.Allocations.Select(a => a.Source == "tman" && marks.TryGetValue(a.Machine + "/" + a.Id, out var w)
                ? a with { Overuse = w } : a).ToList(),
        };
    }

    public void Dispose()
    {
        _timer?.Dispose();
        // A daemon that stops takes its bookings with it: ended by their own ids, bounded. What this misses (a crash, a
        // machine out of reach) the next daemon's sweep ends by the owner label.
        List<Booking> standing;
        lock (_gate) standing = _bookings.Values.Where(b => b.HoldId is not null).ToList();
        if (standing.Count == 0) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task.WhenAll(standing.Select(b => _host.ReleaseBookingAsync(b.Machine, b.HoldId!, cts.Token))).Wait(TimeSpan.FromSeconds(6));
        }
        catch (Exception ex) { ServerLog.Log($"fleet.overuse: releasing bookings at shutdown failed: {ex.GetType().Name}"); }
    }
}
