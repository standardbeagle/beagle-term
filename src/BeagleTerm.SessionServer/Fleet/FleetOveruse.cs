using System.Globalization;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>What the over-use check needs from the daemon. A seam: the tests fake it.</summary>
internal interface IFleetOveruseHost
{
    /// <summary>The current fleet snapshot (the aggregator's, built without registering interest).</summary>
    FleetSnapshotWire Snapshot();

    /// <summary>A terminal's activity (<see cref="ActivityClassifier"/> states), or null when it is not a live process here.</summary>
    string? ActivityOf(string processId);

    /// <summary>A note from BeagleTerm into a terminal: its mailbox, or one typed line. True when it landed.</summary>
    Task<bool> SendAsync(string processId, string text, bool typed, CancellationToken ct);

    /// <summary>Posts a question in the window (a daemon-owned surface, listed under To review). True when it is up.</summary>
    bool Ask(OveruseQuestion question);

    /// <summary>Takes a question down (answered, or the episode ended first).</summary>
    void Withdraw(string ownerProcessId, string questionId);

    /// <summary>Cancels a tman run on a machine for the user (<c>tman kill</c>). True when tman took it.</summary>
    Task<bool> CancelRunAsync(string machine, string runId, CancellationToken ct);

    /// <summary>Asks for a machine's tman to be polled now.</summary>
    void Wake(string machine);

    /// <summary>A bus event; <paramref name="processId"/> is the subject terminal, if any.</summary>
    void Emit(string type, string? processId, object data);

    /// <summary>
    /// Where a run came from, traced now (core's <c>provenance.of</c>): the terminal that started it, on this daemon
    /// or another host the window reaches. Null when it cannot be traced.
    /// </summary>
    Task<OveruseTrace?> TraceAsync(string machine, string runId, CancellationToken ct);

    /// <summary>A note from BeagleTerm into a terminal on another host's daemon (its mailbox, through the window).</summary>
    Task<bool> SendRemoteAsync(string hostKey, string processId, string text, CancellationToken ct);

    /// <summary>
    /// Books the extra a run uses in its machine's queue for as long as its process lives (<c>tman hold --running
    /// --pid</c>), so the queue stops admitting work into room it does not have. True when tman took it.
    /// </summary>
    Task<bool> RaiseBookingAsync(string machine, string? queue, int pid, double cores, long memMb, string incident, CancellationToken ct);

    /// <summary>
    /// The run's project scanned with fleet-caps on its machine (<see cref="FleetCaps"/>): its root and the settings
    /// found that size workers by the host. Null when it could not be scanned (no root, no scanner, unreachable).
    /// </summary>
    Task<(string Root, IReadOnlyList<string> Findings)?> ScanCapsAsync(string machine, string runId, CancellationToken ct);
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
/// <see cref="EndAfter"/> observations in a row under both, or when the run is gone. It is SEVERE — the user is
/// asked without waiting for the agent — when it starves the machine (<see cref="SevereCoresShare"/> of the
/// machine's cores while other runs wait in its queue) or risks an OOM (memory at least <see cref="SevereMemFactor"/>
/// × its booking and <see cref="SevereMemShare"/> of the machine's memory).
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

    internal const double SevereCoresShare = 0.5;
    internal const double SevereMemFactor = 2.0;
    internal const double SevereMemShare = 0.25;

    /// <summary>Machine-wide load nobody booked counts as large from this many cores, or a quarter of the machine.</summary>
    internal const double UnattributedFloor = 4;
    internal const double UnattributedShare = 0.25;

    public static double Threshold(double booked) => Math.Max(Math.Max(booked, 0) * Factor, Math.Max(booked, 0) + Slack);

    /// <summary>The memory over which a run is over its booking; null when it booked none (nothing to be over).</summary>
    public static double? MemThreshold(long? bookedMb) =>
        bookedMb is > 0 and { } b ? Math.Max(b * MemFactor, b + MemSlackMb) : null;

    /// <summary>Starving the machine: half its cores or more, while other work waits in the run's queue.</summary>
    public static bool StarvesMachine(double? measuredCores, double? machineCores, int waiting) =>
        measuredCores is { } m && machineCores is > 0 and { } c && m >= c * SevereCoresShare && waiting > 0;

    /// <summary>An OOM risk: twice its booking or more, and a quarter of the machine's memory or more.</summary>
    public static bool RisksOom(long? memMb, long? bookedMb, long? machineMemMb) =>
        memMb is { } m && machineMemMb is > 0 and { } total && m >= total * SevereMemShare && m >= (bookedMb ?? 0) * SevereMemFactor;

    public static double UnattributedThreshold(double? capacityCores) =>
        Math.Max(UnattributedFloor, (capacityCores ?? 0) * UnattributedShare);

    /// <summary>A running tman run (not a hold, a reservation, or an agents-queue slot).</summary>
    public static bool Eligible(FleetAllocationWire a) =>
        a.Source == "tman" && !a.Hold && a.State == "running" && !AgentSlot(a);

    private static bool AgentSlot(FleetAllocationWire a) =>
        string.Equals(a.Queue, FleetAllocations.AgentsQueue, StringComparison.Ordinal) || a.Kind is "agent" or "subagent";

    /// <summary>How far up a chain of nested runs is followed (a chain longer than this is not a real one).</summary>
    internal const int MaxNesting = 16;

    /// <summary>
    /// What the check judges on one machine: each BOOKING with everything that runs under it. A <c>tman run</c>
    /// started inside another run's tree (the tman shims put every <c>go</c>/<c>dotnet</c> of a fleet-run through
    /// one) is NESTED: tman records its <c>parentId</c>, it books nothing of its own, and it uses the booking it runs
    /// in. Judged alone it is "N cores against 0 booked" — the false incident this exists to stop. So a nested run is
    /// charged to its outermost listed ancestor, the subject's use is the larger of that ancestor's own measure and
    /// the sum of its running nested runs' (whether tman's tree of the outer run includes the nested ones or not,
    /// neither is counted twice), and only the outer booking is compared against it. The outer booking is a running
    /// run, or an admitted hold that has a nested run running in it (a <c>fleet-run hold</c>; tman measures nothing
    /// for a hold itself). A nested run under an agent's slot is that slot's, which this check does not judge; one
    /// whose parent is not listed (it exited, or is another machine's) is judged on its own.
    /// </summary>
    public static IReadOnlyList<OveruseSubject> Subjects(IEnumerable<FleetAllocationWire> machineAllocations)
    {
        var tman = machineAllocations.Where(a => a.Source == "tman").ToList();
        var byId = new Dictionary<string, FleetAllocationWire>(StringComparer.Ordinal);
        foreach (var a in tman) byId.TryAdd(a.TmanId ?? a.Id, a);
        var nestedOf = new Dictionary<string, List<FleetAllocationWire>>(StringComparer.Ordinal);
        var roots = new List<FleetAllocationWire>();
        foreach (var a in tman)
        {
            var root = RootOf(a, byId);
            if (ReferenceEquals(root, a)) { roots.Add(a); continue; }
            if (a.State != "running") continue;
            var key = root.TmanId ?? root.Id;
            (nestedOf.TryGetValue(key, out var l) ? l : nestedOf[key] = []).Add(a);
        }
        var subjects = new List<OveruseSubject>();
        foreach (var root in roots)
        {
            var nested = nestedOf.GetValueOrDefault(root.TmanId ?? root.Id) ?? [];
            var judged = Eligible(root) || (root.Hold && root.State == "held" && nested.Count > 0 && !AgentSlot(root));
            if (!judged) continue;
            subjects.Add(new OveruseSubject(root, nested.Count,
                Larger(root.CpuSeconds, Sum(nested.Select(n => n.CpuSeconds))),
                Larger(root.CurrentCores, Sum(nested.Select(n => n.CurrentCores))),
                Larger(root.CurrentMemMb, Sum(nested.Select(n => n.CurrentMemMb)))));
        }
        return subjects;
    }

    private static FleetAllocationWire RootOf(FleetAllocationWire a, Dictionary<string, FleetAllocationWire> byId)
    {
        var at = a;
        var seen = new HashSet<string>(StringComparer.Ordinal) { a.TmanId ?? a.Id };
        for (var i = 0; i < MaxNesting && at.TmanParentId is { } p && byId.TryGetValue(p, out var parent) && seen.Add(p); i++)
            at = parent;
        return at;
    }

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

    /// <summary>
    /// One poll's reading at <paramref name="at"/>. A poll already seen changes nothing. Over is cores over
    /// <paramref name="threshold"/> or memory over <paramref name="memThreshold"/> (when there is one).
    /// </summary>
    public Change Observe(DateTimeOffset at, double? cpuSeconds, double? sample, double threshold, bool inEpisode,
        long? memMb = null, double? memThreshold = null)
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
/// on this daemon or another host — with what it booked and uses, the options (kill it, let it finish, fix the
/// booking for future runs, restart it fixed) and how to answer (<c>beaglectl fleet overuse reply</c>). The user
/// is asked only when the incident merits it: the agent answers <c>needs-user</c>, nobody can be told, nobody
/// answers within <see cref="EscalateAfter"/> while it stays over, an agent that said it killed the run has not,
/// or it is severe (<see cref="OveruseRule.StarvesMachine"/>, <see cref="OveruseRule.RisksOom"/>). One incident
/// is one question, with a recommended choice; it is taken down when the run ends or drops back under. Load
/// nobody booked (tman's <c>unattributed</c>) has no one to tell, so a large, sustained amount of it is a note to
/// the user, once per episode.
/// </summary>
internal sealed class FleetOveruse : IDisposable
{
    internal static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(5);
    /// <summary>How long the agent has to answer (or, having said it killed the run, to have done it) before the user is asked.</summary>
    internal static readonly TimeSpan EscalateAfter = TimeSpan.FromMinutes(5);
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

    /// <summary>What an agent may answer (<c>beaglectl fleet overuse reply &lt;incident&gt; --action …</c>).</summary>
    internal const string Killed = "killed";
    internal const string Finishing = "finishing";
    internal const string FixedFuture = "fixed-future";
    internal const string Restarting = "restarting";
    internal const string NeedsUser = "needs-user";
    internal static readonly string[] Actions = [Killed, Finishing, FixedFuture, Restarting, NeedsUser];
    internal const int MaxNoteChars = 500;
    /// <summary>Ended incidents still accept a late reply (and say it changed nothing).</summary>
    private const int EndedKept = 64;

    /// <summary><c>BEAGLE_FLEET_OVERUSE=off</c> switches the check off.</summary>
    internal static bool EnabledByEnvironment =>
        !string.Equals(Environment.GetEnvironmentVariable("BEAGLE_FLEET_OVERUSE"), "off", StringComparison.OrdinalIgnoreCase);

    private readonly IFleetOveruseHost _host;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, OveruseMeter> _meters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Episode> _episodes = new(StringComparer.Ordinal);
    private readonly Queue<string> _ended = new();
    private readonly SemaphoreSlim _ticking = new(1, 1);
    private readonly ITimer? _timer;
    private long _seq;

    internal sealed record AgentReply(string Action, string? Note, DateTimeOffset At, string? By);

    internal sealed class Episode
    {
        public required string Key { get; init; }
        public required string Incident { get; init; }
        public required string Machine { get; init; }
        public string? RunId { get; init; }          // null: the machine's unattributed load
        public string? Name { get; init; }
        public string? Queue { get; init; }
        public int? Pid { get; set; }
        public double Booked { get; init; }
        public long? BookedMemMb { get; init; }
        public double Threshold { get; init; }
        public double Measured { get; set; }
        public long? MemMb { get; set; }
        public bool CoresOver { get; set; }
        public bool MemOver { get; set; }
        public bool Severe { get; set; }
        public string? SevereWhy { get; set; }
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

        public bool HasAgent => Owner is not null || RemoteOwner is not null;
        public string? OwnerAddress => RemoteOwner is { } r ? RemoteHost + "/" + r : Owner;

        public string Stage => Decision switch
        {
            CancelChoice => "cancelling",
            LeaveChoice => "left",
            RaiseChoice => "raised",
            _ => Asked ? "asked" : Reply is not null ? "replied" : Told ? "told" : "started",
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
        if (startTimer) _timer = _time.CreateTimer(_ => _ = SafeTickAsync(), null, TickEvery, TickEvery);
    }

    private async Task SafeTickAsync()
    {
        try { await TickAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"fleet.overuse: tick failed: {ex.GetType().Name}"); }
    }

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
            var now = _time.GetUtcNow();
            var started = new List<Episode>();
            var ended = new List<Episode>();
            var wake = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            lock (_gate) Observe(snap, now, started, ended, wake);
            foreach (var m in wake) _host.Wake(m);
            foreach (var ep in ended) End(ep);
            foreach (var ep in started) Begin(ep, snap);
            List<Episode> open;
            lock (_gate) open = _episodes.Values.ToList();
            foreach (var ep in open) await AdvanceAsync(ep, snap, now, ct).ConfigureAwait(false);
        }
        finally { _ticking.Release(); }
    }

    // Under _gate.
    private void Observe(FleetSnapshotWire snap, DateTimeOffset now, List<Episode> started, List<Episode> ended, HashSet<string> wake)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var machine in snap.Machines)
        {
            // A machine that did not answer says nothing about its runs: keep what is known.
            if (machine.State != "ok" || machine.PolledAt is not { } polledMs)
            {
                foreach (var k in _meters.Keys.Where(k => k.StartsWith(machine.Name + "/", StringComparison.OrdinalIgnoreCase)
                    || k == "machine:" + machine.Name)) seen.Add(k);
                continue;
            }
            var at = DateTimeOffset.FromUnixTimeMilliseconds(polledMs);
            var suspect = false;
            foreach (var subject in OveruseRule.Subjects(snap.Allocations.Where(a => string.Equals(a.Machine, machine.Name, StringComparison.OrdinalIgnoreCase))))
            {
                var run = subject.Run;
                var key = machine.Name + "/" + run.Id;
                seen.Add(key);
                var meter = _meters.TryGetValue(key, out var mt) ? mt : _meters[key] = new OveruseMeter();
                var booked = run.Cores ?? 0;
                var threshold = OveruseRule.Threshold(booked);
                _episodes.TryGetValue(key, out var ep);
                var change = meter.Observe(at, subject.CpuSeconds, subject.CurrentCores, threshold, ep is not null,
                    subject.CurrentMemMb, OveruseRule.MemThreshold(run.MemMb));
                if (change == OveruseMeter.Change.Start)
                {
                    ep = new Episode
                    {
                        Key = key, Incident = NewIncident(), Machine = machine.Name, RunId = run.Id, Name = run.Name ?? run.Program ?? run.Id,
                        Queue = run.Queue, Booked = booked, BookedMemMb = run.MemMb, Threshold = threshold, Since = now,
                        AdmittedAt = run.AdmittedAt, Nested = subject.Nested,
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
                    ep.Measured = meter.Measured ?? ep.Measured;
                    ep.MemMb = meter.MemMb ?? ep.MemMb;
                    if (meter.CoresOver || meter.MemOver) (ep.CoresOver, ep.MemOver) = (meter.CoresOver, meter.MemOver);
                    ep.Pid = run.Pid ?? ep.Pid;
                    ep.Nested = Math.Max(ep.Nested, subject.Nested);
                    var waiting = machine.Queues.FirstOrDefault(q => string.Equals(q.Name, run.Queue ?? "default", StringComparison.Ordinal))?.WaitingCount ?? 0;
                    var severe = OveruseRule.RisksOom(ep.MemMb, run.MemMb, machine.Capacity?.MemMb) ? "oom-risk"
                        : OveruseRule.StarvesMachine(ep.Measured, machine.Capacity?.Cores, waiting) ? "starving" : null;
                    if (severe is not null && !ep.Severe) (ep.Severe, ep.SevereWhy) = (true, severe);
                }
                suspect |= meter.Suspect || _episodes.ContainsKey(key);
            }

            // Load nobody booked: machine-wide, the same on every queue.
            if (machine.Queues.FirstOrDefault(q => q.Unattributed is not null)?.Unattributed is { } un)
            {
                var key = "machine:" + machine.Name;
                seen.Add(key);
                var meter = _meters.TryGetValue(key, out var mt) ? mt : _meters[key] = new OveruseMeter();
                var threshold = OveruseRule.UnattributedThreshold(machine.Capacity?.Cores);
                _episodes.TryGetValue(key, out var ep);
                var change = meter.Observe(at, null, un.Cores, threshold, ep is not null);
                if (ep is not null && meter.Measured is { } m) ep.Measured = m;
                if (change == OveruseMeter.Change.Start)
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
                suspect |= meter.Suspect || _episodes.ContainsKey(key);
            }
            if (suspect && now - at >= SuspectPollEvery) wake.Add(machine.Name);
        }
        // A run tman no longer lists (it exited, or was cancelled) ends its episode; its meter goes.
        foreach (var key in _meters.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _meters.Remove(key);
            if (_episodes.Remove(key, out var ep)) ended.Add(ep);
        }
        foreach (var ep in ended)
        {
            _ended.Enqueue(ep.Incident);
            while (_ended.Count > EndedKept) _ended.Dequeue();
        }
    }

    /// <summary>An incident id: unguessable, because naming it is what lets a reply through.</summary>
    private static string NewIncident() => IncidentPrefix + Guid.NewGuid().ToString("N")[..12];

    private void Begin(Episode ep, FleetSnapshotWire snap)
    {
        if (ep.RunId is { } runId && FindRun(snap, ep) is { } run)
        {
            var (owner, how) = ResolveOwner(run, snap.Agents, LocalMachineOf(snap), pid => _host.ActivityOf(pid) is not null);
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

    /// <summary>One episode's next step: find its agent, tell it, nudge it once it is idle, or ask the user.</summary>
    private async Task AdvanceAsync(Episode ep, FleetSnapshotWire snap, DateTimeOffset now, CancellationToken ct)
    {
        if (ep.Decision is not null || ep.Busy) return;
        ep.Busy = true;
        try
        {
            if (!ep.Traced)
            {
                ep.Traced = true;
                await TraceAsync(ep, snap, ct).ConfigureAwait(false);
            }
            if (!ep.CapsScanned && ep.RunId is { } runId && ep.HasAgent)
            {
                // Before the note: what in the project ignores the booking, with file:line, rides in it.
                ep.CapsScanned = true;
                await ScanCapsAsync(ep, runId, ct).ConfigureAwait(false);
            }

            if (ep.Owner is { } owner && !ep.Asked)
            {
                var activity = _host.ActivityOf(owner);
                if (activity is null)
                {
                    // The terminal went: nobody is left to answer, so the user is asked now.
                    ep.Owner = null;
                }
                else if (!ep.Told)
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
                    if (!ep.Severe) return;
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
            else if (ep.RemoteOwner is { } remote && !ep.Told && !ep.Asked)
            {
                ep.Told = true;
                ep.ToldAt = now;
                if (await _host.SendRemoteAsync(ep.RemoteHost!, remote, AgentNote(ep, now), ct).ConfigureAwait(false))
                {
                    Announce(ep, "told", new { mode = "mailbox", host = ep.RemoteHost });
                    if (!ep.Severe) return;
                }
                else
                {
                    // The window could not reach its host: nobody can be told.
                    ServerLog.Log($"fleet.overuse: {ep.Incident} could not reach {ep.OwnerAddress}");
                    ep.RemoteOwner = ep.RemoteHost = null;
                }
            }
            if (!ep.Asked && EscalationOf(ep, now) is { } why) Ask(ep, snap, now, why);
        }
        finally { ep.Busy = false; }
    }

    /// <summary>
    /// Why the user must be asked now, or null while the agent has it in hand: nobody to tell; the agent asked
    /// for the user; severe; no answer within <see cref="EscalateAfter"/>; or "killed" and the run still over
    /// <see cref="EscalateAfter"/> after saying so. Any other answer (finishing, fixed for future runs,
    /// restarting) is the agent handling it, and the user is not asked.
    /// </summary>
    internal static string? EscalationOf(Episode ep, DateTimeOffset now)
    {
        if (!ep.HasAgent) return ep.RunId is null ? "unattributed" : "no-agent";
        if (ep.Reply?.Action == NeedsUser) return "needs-user";
        if (ep.Severe) return ep.SevereWhy ?? "severe";
        if (ep.Reply is null) return ep.ToldAt is { } told && now - told >= EscalateAfter ? "no-reply" : null;
        if (ep.Reply.Action == Killed && now - ep.Reply.At >= EscalateAfter) return "not-killed";
        return null;
    }

    /// <summary>
    /// The run's agent when its labels did not name a terminal here: the origin the snapshot already traced
    /// (FleetOrigins), else core's provenance asked now — a terminal of this daemon, or one on another host the
    /// window reaches.
    /// </summary>
    private async Task TraceAsync(Episode ep, FleetSnapshotWire snap, CancellationToken ct)
    {
        OveruseTrace? trace = null;
        var origin = FindRun(snap, ep)?.Origin;
        if (origin is { ProcessId: { } op } && origin.Method != "unknown")
        {
            if (_host.ActivityOf(op) is not null) trace = new(true, op, null, origin.Name ?? origin.Agent, "provenance:" + origin.Method);
            else if (origin.HostKey is { } hk) trace = new(false, op, hk, origin.Name ?? origin.Agent, "provenance:" + origin.Method);
        }
        if (trace is null && origin is null && ep.RunId is { } id)
        {
            try { trace = await _host.TraceAsync(ep.Machine, id, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { ServerLog.Log($"fleet.overuse: trace failed: {ex.GetType().Name}"); }
        }
        if (trace is null) return;
        if (trace.Local) ep.Owner = trace.ProcessId;
        else (ep.RemoteHost, ep.RemoteOwner) = (trace.HostKey, trace.ProcessId);
        ep.OwnerHow = trace.How;
        ep.OwnerName = trace.Name;
        ServerLog.Log($"fleet.overuse: {ep.Incident} traced to {ep.OwnerAddress} by {trace.How}");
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
        var id = QuestionIdPrefix + Interlocked.Increment(ref _seq).ToString(CultureInfo.InvariantCulture);
        var owner = ep.Owner ?? WindowOwner;
        ep.Escalated = why;
        OveruseQuestion question;
        if (ep.RunId is null)
            question = new OveruseQuestion(id, owner, $"{Cores(ep.Measured)} cores busy on {ep.Machine} outside any booking",
                MachineNote(ep, now), [new(OkChoice, "OK", "primary")]);
        else
        {
            ep.Recommended = RecommendationOf(ep);
            var choices = new List<(string Id, string Label, string Style)>
            {
                (CancelChoice, "Kill it now", "danger"),
                (LeaveChoice, "Let it finish", "default"),
            };
            if (ep.Pid is not null) choices.Add((RaiseChoice, $"Raise its booking to {RaiseTo(ep).Cores} cores" + (RaiseTo(ep).MemMb is { } rm ? $" / {Mem(rm)}" : ""), "default"));
            question = new OveruseQuestion(id, owner, $"A run is using more than it booked on {ep.Machine}",
                UserNote(ep, snap, now),
                choices.Select(c => c.Id == ep.Recommended
                    ? new OveruseChoice(c.Id, c.Label + " (recommended)", "primary")
                    : new OveruseChoice(c.Id, c.Label, c.Style)).ToList());
        }
        ep.Asked = true; // once per incident, whether or not the window took it
        if (!_host.Ask(question))
        {
            ServerLog.Log($"fleet.overuse: {ep.Incident} could not ask about {ep.Machine}/{ep.RunId ?? "unattributed"} (surface refused)");
            return;
        }
        ep.QuestionId = id;
        ep.QuestionOwner = owner;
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
        : ep.Pid is not null ? RaiseChoice
        : CancelChoice;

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
            if (choice == RaiseChoice && ep.Pid is null) return false;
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
        bool ok;
        try { ok = await _host.RaiseBookingAsync(ep.Machine, ep.Queue, ep.Pid!.Value, cores, mem ?? 0, ep.Incident, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"fleet.overuse: raise failed: {ex.GetType().Name}"); ok = false; }
        ServerLog.Log($"fleet.overuse: {ep.Incident} raised {ep.Machine}/{ep.RunId} by {cores} cores/{Mem(mem)} {(ok ? "booked" : "failed")}");
        Announce(ep, ok ? "raised" : "raise-failed", new { cores, memMb = mem });
    }

    // ---- the agent's answer -------------------------------------------------------------------------

    /// <summary>The outcome of <see cref="Reply"/>: accepted (and whether the incident is still open), or a refusal reason.</summary>
    internal sealed record ReplyOutcome(bool Ok, string? Reason, string? Stage = null, bool Open = false);

    /// <summary>
    /// An agent's answer to an incident (<c>fleet.overuseReply</c>). Naming the incident id — sent only to the agent
    /// told — is what lets it through. <c>needs-user</c> puts the question to the user on the next tick; the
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
            if (ep is null) return _ended.Contains(incident) ? new(true, null, "ended", false) : new(false, "not-found");
            if (ep.RunId is null) return new(false, "not-found");
            ep.Reply = new AgentReply(action, string.IsNullOrEmpty(clean) ? null : clean, _time.GetUtcNow(), by);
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

    private static string? LocalMachineOf(FleetSnapshotWire snap) =>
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
            + $"{Minutes(ep, now)}{(ep.Severe ? $" ({SevereText(ep.SevereWhy)} - the user is being asked as well)" : "")}. "
            + $"Options: (1) kill it: tman kill {ep.RunId} on {ep.Machine} (or beaglectl fleet cancel {ep.RunId} --machine {ep.Machine}); "
            + "(2) let it finish, if it is nearly done; "
            + $"(3) fix future runs: cap the tool to $FLEET_RUN_CORES ({n}) (dotnet -m:{n} / DOTNET_PROCESSOR_COUNT={n}, xunit maxParallelThreads={n}, "
            + $"vitest --maxWorkers={n}, jest -w {n}, cargo -j {n}, go -p {n}; a maxWorkers in the project's jest or vitest config, "
            + "such as '100%', overrides the environment: change it there or pass the flag; "
            + $"fleet-caps {ep.CapsRoot ?? "<checkout>"} lists every setting that ignores the booking and --fix caps them) "
            + $"or book what it needs (fleet-run --cores {m}{memFix}); "
            + FleetCaps.Sentence(ep.CapFindings, ep.CapsRoot)
            + $"(4) kill it and restart it fixed - worth it when most of the run is still ahead{(ran is null ? "" : $" (it has run {ran})")}. "
            + $"Answer with: beaglectl fleet overuse reply {ep.Incident} --action killed|finishing|fixed-future|restarting|needs-user --note \"...\" "
            + $"(MCP: fleet_overuse_reply). With no answer in {MinutesOf(EscalateAfter)} while it stays over, the user is asked.";
    }

    internal static string Nudge(Episode ep, DateTimeOffset now) =>
        $"Your tman run '{ep.Name}' on {ep.Machine} is using {Cores(ep.Measured)} cores but booked {Cores(ep.Booked)} (incident {ep.Incident}); "
        + "what to do and how to answer is in your BeagleTerm mailbox (beaglectl msg recv).";

    internal static string UserNote(Episode ep, FleetSnapshotWire snap, DateTimeOffset now)
    {
        var used = ep.MemOver
            ? $"**{Cores(ep.Measured)} cores / {Mem(ep.MemMb)}** against **{Cores(ep.Booked)} cores / {Mem(ep.BookedMemMb)}** booked"
            : $"**{Cores(ep.Measured)} cores** against **{Cores(ep.Booked)}** booked";
        var lines = new List<string>
        {
            $"**{Md(ep.Name)}** (tman run `{Md(ep.RunId)}`) on **{Md(ep.Machine)}** has used {used} for {Minutes(ep, now)}, "
            + $"which slows everything else on {Md(ep.Machine)}.",
        };
        if (ep.Severe) lines.Add($"This is severe: {SevereText(ep.SevereWhy)}.");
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
        lines.Add(ep.Pid is null
            ? "Kill it now, or let it finish."
            : $"Kill it now, let it finish, or raise its booking by what it uses over ({RaiseTo(ep).Cores} cores{(RaiseTo(ep).MemMb is { } rm ? $", {Mem(rm)}" : "")}) so the queue stops admitting work into room it does not have.");
        return string.Join("\n\n", lines);
    }

    private static string SevereText(string? why) => why switch
    {
        "oom-risk" => "its memory risks running the machine out (twice its booking and a quarter of the machine or more)",
        "starving" => "it holds half the machine's cores or more while other runs wait",
        _ => "it is hurting the machine",
    };

    internal static string MachineNote(Episode ep, DateTimeOffset now) =>
        $"**{Md(ep.Machine)}** has had **{Cores(ep.Measured)} cores** busy outside any tman run for {Minutes(ep, now)} "
        + "(processes started without fleet-run or tman). No agent can be told about these; look on the machine itself (top, or Task Manager).";

    private static (double Cores, double? Capacity)? Unattributed(FleetSnapshotWire snap, string machine)
    {
        var m = snap.Machines.FirstOrDefault(x => string.Equals(x.Name, machine, StringComparison.OrdinalIgnoreCase));
        return m?.Queues.FirstOrDefault(q => q.Unattributed is not null)?.Unattributed is { } u ? (u.Cores, m.Capacity?.Cores) : null;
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
            since = ep.Since.ToUnixTimeMilliseconds(),
            owner = ep.Owner,
            ownerAddress = ep.OwnerAddress,
            ownerHow = ep.OwnerHow,
            reply = ep.Reply?.Action,
            escalated = ep.Escalated,
            questionId = ep.QuestionId,
            capFindings = ep.CapFindings.Count,
            detail = extra,
        });

    /// <summary>The snapshot with each over-using run marked (the Fleet panel draws it).</summary>
    public FleetSnapshotWire Annotate(FleetSnapshotWire snap)
    {
        Dictionary<string, FleetOveruseWire> marks;
        lock (_gate)
        {
            if (_episodes.Count == 0) return snap;
            marks = _episodes.Values.Where(e => e.RunId is not null).ToDictionary(
                e => e.Key, e => new FleetOveruseWire(e.Since.ToUnixTimeMilliseconds(), e.Booked, e.Measured, e.Stage, e.Owner,
                    e.Incident, e.Reasons, e.BookedMemMb, e.MemMb, e.Severe, e.Reply?.Action, e.Reply?.Note, e.Escalated,
                    e.RemoteOwner is null ? null : e.OwnerAddress),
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
    }
}
