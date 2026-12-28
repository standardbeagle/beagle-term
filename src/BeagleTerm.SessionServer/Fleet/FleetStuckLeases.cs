using System.Globalization;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>What <see cref="FleetStuckLeases"/> needs of the daemon.</summary>
internal interface IFleetStuckLeasesHost
{
    /// <summary>The current fleet snapshot (the aggregator's).</summary>
    FleetSnapshotWire Snapshot();

    /// <summary>Every lease, this daemon's own or the window's copy of the owner's.</summary>
    IReadOnlyList<FleetLeaseView> Leases();

    /// <summary>The cores a machine keeps busy beyond what its tman booked; null when that is not known now.</summary>
    double? BackgroundCores(FleetSnapshotWire snap, string machine);

    /// <summary>Whether a terminal is a live one of this daemon.</summary>
    bool IsHere(string processId);

    /// <summary>A note from BeagleTerm into the holder's mailbox, on this host or another. True when it arrived, or may have.</summary>
    Task<bool> TellAsync(FleetHolder holder, string text, CancellationToken ct);

    bool Ask(OveruseQuestion question);
    void Withdraw(string ownerProcessId, string questionId);

    /// <summary>What <see cref="FleetStuckLeases.Annotate"/> says has changed.</summary>
    void Changed();
}

/// <summary>
/// When a lease looks stuck, in one place (docs/features/fleet-leases.md, "A lease that looks stuck"). A lease lives as long as
/// its command does, so a command that hangs holds the machine for good, and every sign of life the table asks for goes on.
/// <para>
/// What counts as work: the command itself (its holder reports whether its process tree used CPU or read or wrote anything), a
/// tman run on the leased machine, and a run the holder started or has in a queue anywhere: a command that waits quietly for one
/// of those is doing its job. A lease with none of that looks stuck after <see cref="AfterIdle"/> when the machine has also been
/// measured idle for that long, and after <see cref="AfterUnsure"/> when the machine is busy with something tman did not start, or
/// cannot be read. A holder that does not measure its command (Windows, macOS, an older bctl, a lease with no command) is judged
/// by the machine alone: <see cref="AfterUnsure"/> of measured idleness, and never on a machine that is busy or cannot be read.
/// </para>
/// <para>It is a statement for people and agents to act on. Nothing is released or stopped because of it.</para>
/// </summary>
internal static class StuckLeaseRule
{
    internal static readonly TimeSpan AfterIdle = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan AfterUnsure = TimeSpan.FromHours(2);

    /// <summary>A lease is watched this long before anything is said: a daemon that has just started has not read every machine's runs.</summary>
    internal static readonly TimeSpan LookFirst = TimeSpan.FromMinutes(10);

    /// <summary>More than this kept busy outside tman's bookings is somebody's work; less is a machine's own housekeeping.</summary>
    internal const double BusyCores = 1.0;

    /// <summary>A run that keeps less than this busy only waits, as the lease's own command does.</summary>
    internal const double RunCores = 0.05;

    /// <summary>
    /// Since when nothing has happened, when that is long enough to say so; else null. <paramref name="workedAt"/> is the last time a run
    /// counted as its work, <paramref name="busyAt"/> the last time its machine was not measured idle.
    /// </summary>
    internal static DateTimeOffset? SinceOf(FleetLeaseView lease, DateTimeOffset? workedAt, DateTimeOffset busyAt, DateTimeOffset now)
    {
        if (lease.State != "held" || lease.GrantedAt is not { } since) return null;
        if (lease.Measured && lease.QuietSince is null) return null;
        if (lease.QuietSince is { } quiet && quiet > since) since = quiet;
        if (workedAt is { } worked && worked > since) since = worked;
        var idleSince = busyAt > since ? busyAt : since;
        if (!lease.Measured) return now - idleSince >= AfterUnsure ? idleSince : null;
        return now - idleSince >= AfterIdle || now - since >= AfterUnsure ? since : null;
    }

    /// <summary>How much later than the command's last sign of life a run may have been queued and still be the command's (reports come every 30 s, clocks differ).</summary>
    internal static readonly TimeSpan LaunchSlack = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Whether a run is the lease's work: it runs on the leased machine, or its holder started or queued it anywhere. Starting a run
    /// is work, so one queued after a measured command fell silent is something else its terminal does, and says nothing about it.
    /// </summary>
    internal static bool IsWorkOf(FleetAllocationWire run, FleetLeaseView lease)
    {
        if (run.Source == "lease" || run.Hold || run.Service || run.State == "exited") return false;
        var waits = run.State is "waiting" or "queued";
        var his = (run.Origin?.ProcessId == lease.Holder.ProcessId || run.Owner?.ProcessId == lease.Holder.ProcessId)
            && !(lease.QuietSince is { } quiet && (run.QueuedAt ?? run.AdmittedAt) is { } started
                && started > (quiet + LaunchSlack).ToUnixTimeMilliseconds());
        if (waits) return his;
        // Unknown use counts as use: a run nobody measured is not called idle.
        if (run.CurrentCores is { } cores && cores < RunCores) return false;
        return his || string.Equals(run.Machine, lease.Resource, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Watches the leases by <see cref="StuckLeaseRule"/> on the aggregating daemon. One that looks stuck is marked in the snapshot
/// (<see cref="Annotate"/>: the Fleet panel, the Agents list, the why-line and <c>bctl fleet</c> show it), and its holder gets one
/// message per stretch of silence, by the over-use check's route: the agent first. The user is asked only when somebody waits for
/// the machine and <see cref="EscalateAfter"/> has passed with no answer from the holder, or the holder cannot be reached or
/// says it stopped its command and it still holds, or when the holder asks for them. Nothing is released or stopped here.
/// </summary>
internal sealed class FleetStuckLeases : IDisposable
{
    internal static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan EscalateAfter = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan TellAgainAfter = TimeSpan.FromMinutes(5);
    internal const string QuestionIdPrefix = "beagle-stuck-lease-";
    internal const string IncidentPrefix = "sl-";
    internal const string LeaveChoice = "leave";

    private readonly IFleetStuckLeasesHost _host;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _ticking = new(1, 1);
    private readonly ITimer? _timer;
    private readonly Dictionary<string, Watch> _watches = new(StringComparer.Ordinal);
    /// <summary>
    /// Leases no longer listed. One that ended never comes back; one that does was only out of sight (the window that brings
    /// the owner's rows went away and returned), and its holder is not told a second time about the same silence.
    /// </summary>
    private readonly List<(Watch Watch, DateTimeOffset At)> _unlisted = [];
    internal const int UnlistedKept = 64;
    internal static readonly TimeSpan UnlistedFor = TimeSpan.FromHours(24);

    /// <summary>What is known of one held lease. Mutable only under <see cref="_gate"/>.</summary>
    internal sealed class Watch
    {
        public required FleetLeaseView Lease { get; set; }
        public DateTimeOffset SeenAt { get; set; }
        public DateTimeOffset? WorkedAt { get; set; }
        public DateTimeOffset BusyAt { get; set; }
        /// <summary>Since when it looks stuck (the silence's start) and since when it was called so; null while it does not.</summary>
        public DateTimeOffset? Since { get; set; }
        public DateTimeOffset CalledAt { get; set; }
        /// <summary>The silence the rest is about: a new one, after its command worked again, starts over.</summary>
        public DateTimeOffset? Silence { get; set; }
        public string Incident { get; set; } = NewIncident();
        public DateTimeOffset? TriedAt { get; set; }
        public DateTimeOffset? ToldAt { get; set; }
        public FleetOveruse.AgentReply? Reply { get; set; }
        public string? Escalated { get; set; }
        public string? QuestionId { get; set; }
        public string? QuestionOwner { get; set; }
        public bool Left { get; set; }
        /// <summary>How many wait for its machine, and since when somebody has.</summary>
        public int Waiting { get; set; }
        public DateTimeOffset? WaitedSince { get; set; }

        public string Stage => Left ? "left" : QuestionId is not null ? "asked" : Reply is not null ? "replied" : ToldAt is not null ? "told" : "started";

        public void StartOver()
        {
            (Since, Incident, TriedAt, ToldAt, Reply, Escalated, Left) = (null, NewIncident(), null, null, null, null, false);
        }
    }

    private static string NewIncident() => IncidentPrefix + Guid.NewGuid().ToString("N")[..12];

    public FleetStuckLeases(IFleetStuckLeasesHost host, TimeProvider? time = null, bool startTimer = true)
    {
        _host = host;
        _time = time ?? TimeProvider.System;
        if (startTimer) _timer = _time.CreateTimer(CallbackGuard.ForTimer("stuck lease check", m => ServerLog.Log(m), () => _ = SafeTickAsync()), null, TickEvery, TickEvery);
    }

    /// <summary>Longer than this between two looks (a sleeping computer), and what happened meanwhile is not known.</summary>
    internal static readonly TimeSpan Gap = TimeSpan.FromMinutes(5);
    private DateTimeOffset? _lookedAt;

    /// <summary>Test seam: the held leases watched.</summary>
    internal IReadOnlyList<Watch> Watches { get { lock (_gate) return _watches.Values.ToList(); } }

    private async Task SafeTickAsync()
    {
        try { await TickAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"fleet.stuckLease: tick failed: {ex.GetType().Name}"); }
    }

    public async Task TickAsync(CancellationToken ct)
    {
        if (!await _ticking.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            var leases = _host.Leases();
            if (leases.Count == 0 && Watches.Count == 0) return;
            var snap = _host.Snapshot();
            var now = _time.GetUtcNow();
            var tell = new List<(Watch Watch, FleetHolder Holder, string Incident, string Text)>();
            var ask = new List<OveruseQuestion>();
            var withdraw = new List<(string Owner, string Id)>();
            bool changed;
            lock (_gate)
            {
                var before = Marks();
                if (now - _lookedAt > Gap)
                    foreach (var w in _watches.Values) { TakeDown(w, withdraw); LookAfresh(w, now); }
                _lookedAt = now;
                Observe(leases, snap, now, withdraw);
                foreach (var w in _watches.Values)
                    if (w.Since is not null) Advance(w, now, tell, ask, withdraw);
                changed = !before.SequenceEqual(Marks());
            }
            foreach (var (owner, id) in withdraw) _host.Withdraw(owner, id);
            foreach (var q in ask) Post(q);
            foreach (var (watch, holder, incident, text) in tell)
            {
                bool arrived;
                try { arrived = await _host.TellAsync(holder, text, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { arrived = false; }
                ServerLog.Log($"fleet.stuckLease: {incident} on {watch.Lease.Resource} {(arrived ? "told" : "could not tell")} {holder.Address}/{holder.ProcessId}");
                lock (_gate)
                    if (arrived && watch.Incident == incident) { watch.ToldAt = _time.GetUtcNow(); changed = true; }
            }
            if (changed) _host.Changed();
        }
        finally { _ticking.Release(); }
    }

    // Under _gate.
    private List<(string, FleetStuckWire)> Marks() =>
        _watches.Values.Where(w => w.Since is not null).Select(w => (w.Lease.Id, WireOf(w))).ToList();

    // Under _gate.
    private void Observe(IReadOnlyList<FleetLeaseView> leases, FleetSnapshotWire snap, DateTimeOffset now, List<(string, string)> withdraw)
    {
        var held = leases.Where(l => l.State == "held" && l.Resource is not null).ToDictionary(l => l.Id, StringComparer.Ordinal);
        foreach (var gone in _watches.Keys.Where(id => !held.ContainsKey(id)).ToList())
        {
            TakeDown(_watches[gone], withdraw);
            _unlisted.Add((_watches[gone], now));
            _watches.Remove(gone);
        }
        _unlisted.RemoveAll(u => now - u.At > UnlistedFor);
        if (_unlisted.Count > UnlistedKept) _unlisted.RemoveRange(0, _unlisted.Count - UnlistedKept);
        foreach (var lease in held.Values)
        {
            if (!_watches.TryGetValue(lease.Id, out var w))
            {
                w = _unlisted.FirstOrDefault(u => u.Watch.Lease.Id == lease.Id).Watch ?? new Watch { Lease = lease, Silence = lease.QuietSince };
                _unlisted.RemoveAll(u => u.Watch == w);
                LookAfresh(w, now);
                _watches[lease.Id] = w;
            }
            w.Lease = lease;
            if (snap.Allocations.Any(a => StuckLeaseRule.IsWorkOf(a, lease))) w.WorkedAt = now;
            // A machine that cannot be read was not measured idle; that alone does not take back what was said while it could be.
            if (_host.BackgroundCores(snap, lease.Resource!) is { } background ? background >= StuckLeaseRule.BusyCores : w.Since is null) w.BusyAt = now;

            // Its command worked in between: whatever was said about the last silence is over.
            if (lease.QuietSince is null ? lease.Measured : lease.QuietSince != w.Silence)
            {
                if (w.Silence is not null) { TakeDown(w, withdraw); w.StartOver(); }
                w.Silence = lease.QuietSince;
            }

            var waiters = leases.Where(l => l.State == "queued" && WaitsFor(l, lease)).ToList();
            w.Waiting = waiters.Count;
            w.WaitedSince = waiters.Count == 0 ? null : waiters.Min(l => l.RequestedAt);

            var since = now - w.SeenAt < StuckLeaseRule.LookFirst ? null
                // A silent command stays silent whatever else its machine does; only work of its own ends it.
                : w.Since is { } said && lease is { Measured: true, QuietSince: not null } && !(w.WorkedAt > said) ? said
                : StuckLeaseRule.SinceOf(lease, w.WorkedAt, w.BusyAt, now);
            if (w.Since is null && !FleetOveruse.TakesUp) since = null;
            if (since is not null && w.Since is null)
            {
                w.CalledAt = now;
                var basis = lease.Measured ? "its own silence" : "nothing runs there";
                ServerLog.Log($"fleet.stuckLease: {w.Incident} lease {lease.Id} on {lease.Resource} looks stuck ({basis}, {Dur(now - since.Value)})");
            }
            // Something happened: if it falls silent once more, that is another matter, with its own note.
            if (since is null && w.Since is not null) { TakeDown(w, withdraw); w.StartOver(); }
            // Looked at afresh, and its machine was not seen idle for long enough: with no report of the command's own, a new silence.
            else if (since is null && !lease.Measured && w.ToldAt is not null && now - w.SeenAt >= StuckLeaseRule.LookFirst) w.StartOver();
            // Keeps its first time: unread for a moment, a machine would otherwise move it on every tick.
            w.Since = since is null ? null : w.Since ?? since;
        }
    }

    /// <summary>What its machine did while nobody looked is not known, so it counts as busy until now. What was said of this silence stays said.</summary>
    private static void LookAfresh(Watch w, DateTimeOffset now) => (w.SeenAt, w.BusyAt, w.Since) = (now, now, null);

    private static bool WaitsFor(FleetLeaseView waiter, FleetLeaseView held) =>
        string.Equals(waiter.Target, held.Resource, StringComparison.OrdinalIgnoreCase)
        || string.Equals(waiter.Target, held.Kind, StringComparison.OrdinalIgnoreCase);

    // Under _gate.
    private static void TakeDown(Watch w, List<(string, string)> withdraw)
    {
        if (w is { QuestionId: { } id, QuestionOwner: { } owner }) withdraw.Add((owner, id));
        (w.QuestionId, w.QuestionOwner, w.Escalated) = (null, null, null);
    }

    // Under _gate.
    private void Advance(Watch w, DateTimeOffset now, List<(Watch, FleetHolder, string, string)> tell, List<OveruseQuestion> ask, List<(string, string)> withdraw)
    {
        if (w.ToldAt is null && w.Reply is null && !(now - w.TriedAt < TellAgainAfter))
        {
            w.TriedAt = now;
            tell.Add((w, w.Lease.Holder, w.Incident, HolderNote(w, now)));
        }
        var why = w.Left ? null : EscalationOf(w, now);
        if (why is null) { if (w.QuestionId is not null) TakeDown(w, withdraw); return; }
        if (w.QuestionId is not null)
        {
            if (w.Escalated == why) return;
            TakeDown(w, withdraw); // the holder asks for the user now, and says why: the card up says something else
        }
        // Random, as the over-use check's: a live upgrade carries a terminal's cards to the next daemon.
        var id = QuestionIdPrefix + Guid.NewGuid().ToString("N")[..12];
        var owner = _host.IsHere(w.Lease.Holder.ProcessId) ? w.Lease.Holder.ProcessId : FleetOveruse.WindowOwner;
        // Answerable before it is visible.
        (w.QuestionId, w.QuestionOwner, w.Escalated) = (id, owner, why);
        ask.Add(new OveruseQuestion(id, owner, $"The lease on {w.Lease.Resource} looks stuck", UserNote(w, now, why),
            [new OveruseChoice(LeaveChoice, "Leave it", "default")]));
    }

    /// <summary>Why the user is asked now, or null. Somebody has to be kept waiting, unless the holder itself asks for them.</summary>
    internal static string? EscalationOf(Watch w, DateTimeOffset now)
    {
        if (w.Reply?.Action == FleetOveruse.NeedsUser) return FleetOveruse.NeedsUser;
        if (w.WaitedSince is not { } waited) return null;
        var from = waited > w.CalledAt ? waited : w.CalledAt;
        var last = w.Reply?.At ?? w.ToldAt;
        if (last > from) from = last.Value;
        if (now - from < EscalateAfter) return null;
        if (w.Reply is { } reply) return reply.Action == FleetOveruse.Killed ? "not-killed" : null;
        return w.ToldAt is null ? "no-agent" : "no-reply";
    }

    private void Post(OveruseQuestion q)
    {
        if (_host.Ask(q)) { ServerLog.Log($"fleet.stuckLease: asked {q.Id} on {q.OwnerProcessId}"); return; }
        ServerLog.Log($"fleet.stuckLease: could not ask {q.Id} (surface refused)");
        lock (_gate)
            foreach (var w in _watches.Values.Where(w => w.QuestionId == q.Id)) (w.QuestionId, w.QuestionOwner, w.Escalated) = (null, null, null);
    }

    /// <summary>The window answered or dismissed one of these questions: the lease stays, and the user is not asked about this silence again.</summary>
    public bool TryAnswer(string ownerProcessId, string questionId, string? choice)
    {
        if (!questionId.StartsWith(QuestionIdPrefix, StringComparison.Ordinal) || choice is not (null or LeaveChoice)) return false;
        lock (_gate)
        {
            if (_watches.Values.FirstOrDefault(w => w.QuestionId == questionId && w.QuestionOwner == ownerProcessId) is not { } w) return false;
            w.Left = true;
            (w.QuestionId, w.QuestionOwner, w.Escalated) = (null, null, null);
        }
        _host.Withdraw(ownerProcessId, questionId);
        _host.Changed();
        return true;
    }

    /// <summary>
    /// The holder's answer (<c>fleet.overuseReply</c>), with the over-use check's own words for it. Only the terminal
    /// that holds the lease (<paramref name="from"/>, as proven) may answer.
    /// </summary>
    public FleetOveruse.ReplyOutcome Reply(string? incident, string? action, string? note, string? by, FleetHolder? from)
    {
        if (string.IsNullOrEmpty(incident) || incident.Length > 64 || action is null || !FleetOveruse.Actions.Contains(action, StringComparer.Ordinal))
            return new(false, "bad-request");
        var clean = note is null ? null : new string(note.Where(c => !char.IsControl(c)).Take(FleetOveruse.MaxNoteChars).ToArray()).Trim();
        string stage;
        bool open;
        lock (_gate)
        {
            if (_watches.Values.FirstOrDefault(w => w.Incident == incident) is not { } w) return new(false, "not-found");
            if (from is null || !w.Lease.Holder.SameAs(from)) return new(false, "not-yours");
            w.Reply = new FleetOveruse.AgentReply(action, string.IsNullOrEmpty(clean) ? null : clean, _time.GetUtcNow(), by);
            if (action == FleetOveruse.NeedsUser) w.Left = false;
            (stage, open) = (w.Stage, w.Since is not null);
        }
        ServerLog.Log($"fleet.stuckLease: {incident} holder replied {action}{(by is null ? "" : " by " + by)}");
        _host.Changed();
        return new(true, null, stage, open);
    }

    /// <summary>The snapshot with each lease that looks stuck marked.</summary>
    public FleetSnapshotWire Annotate(FleetSnapshotWire snap)
    {
        Dictionary<string, FleetStuckWire> marks;
        lock (_gate) marks = Marks().ToDictionary(m => m.Item1, m => m.Item2, StringComparer.Ordinal);
        return marks.Count == 0 ? snap : snap with
        {
            Allocations = snap.Allocations.Select(a => a.Source == "lease" && marks.TryGetValue(a.Id, out var m) ? a with { Stuck = m } : a).ToList(),
        };
    }

    private static FleetStuckWire WireOf(Watch w) => new(w.Since!.Value.ToUnixTimeMilliseconds(), w.Lease.Measured, w.Stage, w.Incident,
        w.Waiting > 0 ? w.Waiting : null, w.Reply?.Action, w.Reply?.Note, w.Escalated);

    // ---- the words: lengths of time only, which read the same in every time zone ---------------------

    private static string What(Watch w, DateTimeOffset now) => w.Lease.Measured
        ? $"for {Dur(now - w.Since!.Value)} the command holding it has used no CPU and read or written nothing, and no run of its own has been active"
        : $"for {Dur(now - w.Since!.Value)} nothing has run on {w.Lease.Resource}";

    private static string HolderNote(Watch w, DateTimeOffset now) =>
        $"Your lease on {w.Lease.Resource} looks stuck: {What(w, now)}."
        + (w.Lease.Reason is { } reason ? $" (Lease {w.Lease.Id}: {reason}.)" : $" (Lease {w.Lease.Id}.)")
        + (w.Waiting > 0 ? $" {Waiters(w.Waiting)} for {w.Lease.Resource}." : "")
        + (w.Lease.Measured
            ? " If the command hangs, stop it (the lease ends with it) and run it again with a time limit."
            : $" If you are done with it: bctl fleet release {w.Lease.Id}.")
        + $" If it is fine as it is, say so: bctl fleet overuse reply {w.Incident} --action finishing --note \"why\" (MCP: fleet_overuse_reply);"
        + " killed, restarting and needs-user are the other answers. Nothing is stopped or released for you."
        + $" With no answer in {Dur(EscalateAfter)} while somebody waits for the machine, the user is asked.";

    private static string UserNote(Watch w, DateTimeOffset now, string why) =>
        $"**{w.Lease.Holder.Name ?? w.Lease.Holder.ProcessId}** holds **{w.Lease.Resource}**"
        + (w.Lease.Reason is { } reason ? $" ({reason})" : "") + $": {What(w, now)}."
        + (w.Waiting > 0 ? $" {Waiters(w.Waiting)} for it." : "") + "\n\n"
        + why switch
        {
            FleetOveruse.NeedsUser => "Its agent asks for you" + (w.Reply?.Note is { } n ? $": \"{n}\"." : "."),
            "not-killed" => "Its agent said it stopped the command, but the lease is still held.",
            "no-agent" => "Its agent could not be told.",
            _ => "Its agent was told and has not answered.",
        }
        + "\n\nTo give the machine to the next in line, press Release on the lease in the Fleet view. That does not stop the command.";

    private static string Waiters(int n) => n == 1 ? "1 request waits" : $"{n} requests wait";

    internal static string Dur(TimeSpan t)
    {
        var minutes = Math.Max(1, (long)t.TotalMinutes);
        return minutes < 60 ? string.Create(CultureInfo.InvariantCulture, $"{minutes} min")
            : minutes % 60 == 0 ? string.Create(CultureInfo.InvariantCulture, $"{minutes / 60} h")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes / 60} h {minutes % 60} min");
    }

    public void Dispose() => _timer?.Dispose();
}

/// <summary><see cref="IFleetStuckLeasesHost"/> over the daemon's own parts; messages and questions go the over-use check's way.</summary>
internal sealed class FleetStuckLeasesHost(FleetAllocations allocations, ProcessRpcHandler processes, IFleetOveruseHost overuse, MessageRpcHandler messages)
    : IFleetStuckLeasesHost
{
    public FleetSnapshotWire Snapshot() => overuse.Snapshot();
    public IReadOnlyList<FleetLeaseView> Leases() => allocations.CurrentLeases();
    public bool IsHere(string processId) => processes.TryGetLiveProcess(processId, out _);
    public bool Ask(OveruseQuestion question) => overuse.Ask(question);
    public void Withdraw(string ownerProcessId, string questionId) => overuse.Withdraw(ownerProcessId, questionId);
    public void Changed() => allocations.MarkDirty();

    /// <summary>An older reading says nothing about now. Above every wait between two polls of a machine that answers.</summary>
    internal static readonly TimeSpan ReadingFor = TimeSpan.FromMinutes(5);

    public double? BackgroundCores(FleetSnapshotWire snap, string machine)
    {
        var polled = snap.Machines.FirstOrDefault(m => string.Equals(m.Name, machine, StringComparison.OrdinalIgnoreCase))?.PolledAt;
        if (!(snap.At - polled <= (long)ReadingFor.TotalMilliseconds)) return null;
        // A host with two surfaces has each side's measured use in its split; one with a single surface has only its own poll.
        foreach (var side in snap.Hosts.SelectMany(h => h.Split?.Sides ?? []))
            if (string.Equals(side.Machine, machine, StringComparison.OrdinalIgnoreCase))
                return side is { State: "ok", Measured: { State: "measured" } m } ? m.Background?.Cores ?? m.Cores : null;
        return allocations.Poller(machine)?.Last is { State: "ok", Queue: { } queue, PolledAt: { } at }
            && FleetUsageSample.From(at, queue) is { Measured: true } sample ? FleetPairs.Unbooked(sample, queue).Cores : null;
    }

    public async Task<bool> TellAsync(FleetHolder holder, string text, CancellationToken ct) =>
        IsHere(holder.ProcessId) ? await overuse.SendAsync(holder.ProcessId, text, typed: false, ct).ConfigureAwait(false)
        : holder.Host == FleetHolder.LocalHost ? false
        // One that may have arrived is not sent again: the holder would read the same note twice.
        : await messages.SendFromDaemonToHostAsync(holder.Address, holder.ProcessId, FleetOveruse.SenderName, text, ct).ConfigureAwait(false) != false;
}
