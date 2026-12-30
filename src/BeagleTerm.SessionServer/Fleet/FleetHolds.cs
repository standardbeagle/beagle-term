using BeagleTerm.Utilities;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>What a reservation asks for. Facts from the caller; this daemon decides the tman command.</summary>
internal sealed record ReserveSpec(
    string Machine,
    string? Queue,
    string Kind,
    double? Cores = null,
    long? MemMb = null,
    int? Slots = null,
    string? Reason = null,
    FleetHolder? Holder = null,
    string? AgentSession = null,
    string? Program = null,
    string? AgentLabel = null,
    string? Parent = null,
    TimeSpan? Ttl = null,
    bool Running = false,
    string? Origin = null);

/// <summary>A tman hold this daemon started and supervises. Mutable only under <see cref="FleetHolds"/>' lock.</summary>
internal sealed class FleetHold
{
    public required string Id { get; init; }
    public required ReserveSpec Spec { get; init; }
    public required DateTimeOffset QueuedAt { get; init; }
    public string State { get; set; } = "waiting"; // waiting | held | ended
    public string? TmanId { get; set; }
    public int? Position { get; set; }
    public DateTimeOffset? AdmittedAt { get; set; }
    public string? EndedWhy { get; set; }
    /// <summary>The terminal an agent slot admitted (the gate binds it after the spawn).</summary>
    public string? BoundProcessId { get; set; }
    /// <summary>The slot or cost the hold was actually booked with (after degrading to what the tman supports).</summary>
    public int? BookedSlots { get; set; }
    public double? BookedCores { get; set; }
    public long? BookedMemMb { get; set; }
    public string? BookedQueue { get; set; }
    /// <summary>
    /// A <c>tman hold --wait</c>: its tman exits once admitted and the hold lives on in tman's store,
    /// owned by <c>--pid</c> (this daemon) until <c>tman release &lt;id&gt;</c>. An older tman keeps a
    /// <c>tman hold</c> process for as long as the hold lasts instead.
    /// </summary>
    public bool Detached { get; set; }
    internal IHoldProcess? Process { get; set; }
    internal ITimer? Expiry { get; set; }
    /// <summary>
    /// How many times this hold was re-taken (<see cref="FleetHolds.RetakeAsync"/>): each re-take is a
    /// new <c>tman hold</c> under the same id, labelled <see cref="Label"/>, so the snapshot, the
    /// spawn's wait and a Cancel keep naming one allocation while tman sees a fresh booking.
    /// </summary>
    public int Generation { get; set; }
    /// <summary>Why it was last re-taken (<c>slots-added</c>, <c>room</c>, <c>retry</c>); null until it is.</summary>
    public string? RetakenWhy { get; set; }
    public DateTimeOffset? RetakenAt { get; set; }
    /// <summary>A re-take is between ending the old booking and starting the new one.</summary>
    internal bool Retaking { get; set; }
    /// <summary>The <c>bthold</c> label of the CURRENT booking: the id, then <c>id.N</c> after the Nth re-take.</summary>
    public string Label => FleetHolds.LabelOf(Id, Generation);
    internal TaskCompletionSource<bool> Admission { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>A running <c>tman hold</c>.</summary>
internal interface IHoldProcess : IDisposable
{
    Task<int> Exited { get; }
    void Stop();
}

/// <summary>Starts a <c>tman hold</c>, every output line (both streams) to <c>onLine</c>; null when the program could not be started at all.</summary>
internal interface IHoldLauncher
{
    IHoldProcess? Start(string file, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, Action<string> onLine);
}

/// <summary>
/// The daemon's own tman holds (docs/features/fleet-allocation.md): reservations made by
/// <c>fleet.reserve</c> and the agent slots the spawn gate takes. A hold is a supervised
/// <c>tman hold</c> child of this daemon — so it waits in tman's queue like any booking, is admitted
/// by tman's rules, and ends when the daemon ends it (release, its holder's exit, its TTL) or when
/// the daemon itself dies (<c>--pid</c> is the daemon's own pid on this host).
/// </summary>
internal sealed class FleetHolds : IDisposable
{
    internal const int MaxHolds = 256;

    private readonly IHoldLauncher _launcher;
    private readonly Func<string, ITmanTransport?> _transportFor;
    private readonly Func<string, TmanCaps> _capsOf;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly CallbackGuard _expiryGuard = new("fleet hold expiry", m => ServerLog.Log(m));
    // The launcher's output events: what escapes them ends the daemon.
    private readonly CallbackGuard _lineGuard = new("fleet hold output line", m => ServerLog.Log(m));
    private readonly Dictionary<string, FleetHold> _holds = new(StringComparer.Ordinal);

    /// <summary>A hold changed: <c>queued</c>, <c>admitted</c>, <c>position</c>, <c>ended</c>.</summary>
    public Action<FleetHold, string>? Changed { get; set; }

    /// <summary>Test seam: how a tman command that ends a booking by id runs.</summary>
    internal Func<ITmanTransport, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<TmanResult>> RunTman { get; set; } = TmanExec.RunAsync;

    /// <summary>The pid a local hold is tied to; the daemon's own by default.</summary>
    internal int OwnerPid { get; set; } = Environment.ProcessId;

    /// <param name="transportFor">The way to a machine's tman; null for one this daemon cannot reach.</param>
    /// <param name="capsOf">What the machine's tman supports (slots, hold --json, its queues).</param>
    public FleetHolds(IHoldLauncher launcher, Func<string, ITmanTransport?> transportFor, Func<string, TmanCaps> capsOf, TimeProvider? time = null)
    {
        _launcher = launcher;
        _transportFor = transportFor;
        _capsOf = capsOf;
        _time = time ?? TimeProvider.System;
    }

    public IReadOnlyList<FleetHold> List()
    {
        lock (_gate) return _holds.Values.ToList();
    }

    public FleetHold? Get(string id)
    {
        lock (_gate) return _holds.GetValueOrDefault(id);
    }

    /// <summary>
    /// Starts a hold. Returns at once, queued (or with an error reason: <c>busy</c>, <c>unreachable</c>,
    /// <c>no-tman</c>, <c>invalid</c>); <see cref="WaitAdmittedAsync"/> waits for tman's admission.
    /// </summary>
    public (FleetHold? Hold, string? Error) Start(ReserveSpec spec)
    {
        var transport = _transportFor(spec.Machine);
        if (transport is null) return (null, "unknown");
        var caps = _capsOf(spec.Machine);
        if (!caps.HasTman) return (null, caps.State == "unreachable" ? "unreachable" : "no-tman");

        var hold = new FleetHold
        {
            Id = "fa-" + Guid.NewGuid().ToString("N")[..12],
            Spec = spec,
            QueuedAt = _time.GetUtcNow(),
        };
        var args = HoldArgs(spec, hold.Label, caps, transport.ViaSsh ? null : OwnerPid, hold);
        (string File, IReadOnlyList<string> Args) cmd;
        try { cmd = transport.CommandFor(args); }
        catch (ArgumentException) { return (null, "invalid"); }

        lock (_gate)
        {
            if (_holds.Count >= MaxHolds) return (null, "busy");
            _holds[hold.Id] = hold;
        }
        var process = Launch(hold, transport, cmd, generation: 0);
        if (process is null)
        {
            lock (_gate) _holds.Remove(hold.Id);
            return (null, transport.ViaSsh ? "unreachable" : "no-tman");
        }
        bool endedMeanwhile;
        lock (_gate)
        {
            endedMeanwhile = hold.State == "ended";
            if (!endedMeanwhile) hold.Process = process;
        }
        if (endedMeanwhile)
        {
            // Its holder went, or it was cancelled, while its tman was being started: that end had no process to stop.
            try { process.Stop(); } catch (Exception ex) { ServerLog.Log($"fleet: stopping hold {hold.Id}: {ex.GetType().Name}"); }
            process.Dispose();
            return (hold, null);
        }
        WatchExit(hold, process, generation: 0);
        if (spec.Ttl is { } ttl && ttl > TimeSpan.Zero)
            hold.Expiry = _time.CreateTimer(_ => _expiryGuard.Invoke(() => Release(hold.Id, "expired")), null, ttl, Timeout.InfiniteTimeSpan);
        Changed?.Invoke(hold, "queued");
        return (hold, null);
    }

    private IHoldProcess? Launch(FleetHold hold, ITmanTransport transport, (string File, IReadOnlyList<string> Args) cmd, int generation)
    {
        Dictionary<string, string>? env = null;
        // tman files a hold under the agent session it reads from the environment, as it does a run.
        if (!transport.ViaSsh && hold.Spec.AgentSession is { } session && TmanExec.IsPlainWord(session))
            env = new() { ["CLAUDE_CODE_SESSION_ID"] = session };
        return _launcher.Start(cmd.File, cmd.Args, env, line => _lineGuard.Invoke(() => OnLine(hold, generation, line)));
    }

    private void WatchExit(FleetHold hold, IHoldProcess process, int generation) =>
        _ = process.Exited.ContinueWith(t => OnExited(hold, process, generation, t.IsCompletedSuccessfully ? t.Result : -1), TaskScheduler.Default);

    /// <summary>
    /// Re-takes a WAITING hold: ends its tman booking and books it again, under the same id, without
    /// the wait ending — whoever waits on <see cref="WaitAdmittedAsync"/> goes on waiting and is
    /// admitted by the new booking. This is how a waiter judged against a stale budget gets judged
    /// again: tman up to 0.8.1 reads a queue's budget once, when the waiter starts, so raising the
    /// budget never admits a booking that was already waiting; a new <c>tman hold</c> reads it fresh.
    /// <para>
    /// The old booking is ended FIRST, and awaited: tman keeps arrival order, so a new booking behind
    /// our own stale one would wait behind it. It is ended by killing its process and, where tman owns
    /// it (<c>--wait</c>) or it is remote, by id; a superseded label tman still lists is ended again at
    /// the next report (<see cref="ApplyReport"/>), so a re-take never leaves two bookings — not even
    /// when a tman that re-reads its budget admitted the old one in the same moment.
    /// </para>
    /// False when the hold is not waiting (admitted, ended, already being re-taken) or not here.
    /// </summary>
    public async Task<bool> RetakeAsync(string id, string why)
    {
        FleetHold? hold;
        IHoldProcess? old;
        string? oldTmanId;
        string oldLabel;
        bool oldDetached;
        int generation;
        lock (_gate)
        {
            if (!_holds.TryGetValue(id, out hold) || hold.State != "waiting" || hold.Retaking) return false;
            hold.Retaking = true;
            old = hold.Process;
            oldTmanId = hold.TmanId;
            oldLabel = hold.Label;
            oldDetached = hold.Detached;
            generation = ++hold.Generation;
            // With the number, under one lock: the gate's loop reads both, and says a re-take only once.
            hold.RetakenWhy = why;
            hold.Process = null;
            hold.TmanId = null;
            hold.Position = null;
            Retire(oldLabel);
        }
        var transport = _transportFor(hold.Spec.Machine);
        try { old?.Stop(); } catch (Exception ex) { ServerLog.Log($"fleet: stopping hold {hold.Id} for a re-take: {ex.GetType().Name}"); }
        old?.Dispose();
        if (oldTmanId is not null && TmanExec.IsPlainWord(oldTmanId) && transport is not null && (oldDetached || transport.ViaSsh))
            await EndByIdAsync(transport, oldTmanId).ConfigureAwait(false);

        var caps = _capsOf(hold.Spec.Machine);
        IHoldProcess? process = null;
        if (transport is not null && caps.HasTman)
        {
            lock (_gate)
            {
                if (hold.State == "ended") { hold.Retaking = false; return false; }
            }
            try
            {
                var args = HoldArgs(hold.Spec, LabelOf(hold.Id, generation), caps, transport.ViaSsh ? null : OwnerPid, hold);
                process = Launch(hold, transport, transport.CommandFor(args), generation);
            }
            catch (ArgumentException) { process = null; }
        }
        bool endedMeanwhile;
        lock (_gate)
        {
            hold.Retaking = false;
            endedMeanwhile = hold.State == "ended";
            if (!endedMeanwhile && process is not null)
            {
                hold.Process = process;
                hold.RetakenAt = _time.GetUtcNow();
            }
        }
        if (endedMeanwhile)
        {
            // Cancelled while the new booking was being made: it goes too (its label is retired with the hold's).
            try { process?.Stop(); } catch (Exception) { /* gone */ }
            process?.Dispose();
            return false;
        }
        if (process is null)
        {
            // The old booking is gone and no new one could be made: the wait ends as tman refusing it,
            // which the gate reads as "start without a slot" — it never stops the user's work.
            ServerLog.Log($"fleet: re-taking hold {hold.Id} on {hold.Spec.Machine} failed; ending it");
            EndAs(hold, "refused");
            return false;
        }
        WatchExit(hold, process, generation);
        ServerLog.Log($"fleet: hold {hold.Id} on {hold.Spec.Machine} re-taken ({why}), booking {generation}");
        Changed?.Invoke(hold, "retaken");
        return true;
    }

    /// <summary>Ends a hold that tman (or a failed re-take) ended, telling its waiter it was not admitted.</summary>
    private void EndAs(FleetHold hold, string why)
    {
        lock (_gate)
        {
            if (hold.State == "ended") return;
            hold.State = "ended";
            hold.EndedWhy = why;
            _holds.Remove(hold.Id);
            Retire(hold.Label);
        }
        hold.Expiry?.Dispose();
        hold.Admission.TrySetResult(false);
        Changed?.Invoke(hold, "ended");
    }

    // ---- superseded bookings ----------------------------------------------------------------------

    /// <summary>How long an ended or superseded booking's label is watched for in tman's reports.</summary>
    internal static readonly TimeSpan RetiredFor = TimeSpan.FromMinutes(10);
    internal const int MaxRetired = 256;
    // label → when it was retired, and the tman ids already asked to end (under _gate)
    private readonly Dictionary<string, (DateTimeOffset At, HashSet<string> Asked)> _retired = new(StringComparer.Ordinal);

    // Under _gate.
    private void Retire(string label)
    {
        var now = _time.GetUtcNow();
        foreach (var stale in _retired.Where(r => now - r.Value.At > RetiredFor).Select(r => r.Key).ToList()) _retired.Remove(stale);
        while (_retired.Count >= MaxRetired) _retired.Remove(_retired.MinBy(r => r.Value.At).Key);
        _retired[label] = (now, new HashSet<string>(StringComparer.Ordinal));
    }

    /// <summary>The <c>bthold</c> label of a hold's Nth booking.</summary>
    internal static string LabelOf(string id, int generation) =>
        generation == 0 ? id : id + "." + generation.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The hold id and booking a <c>bthold</c> label names (<c>fa-x</c> → (fa-x, 0); <c>fa-x.2</c> → (fa-x, 2)).</summary>
    internal static (string Id, int Generation) ParseLabel(string label)
    {
        var dot = label.LastIndexOf('.');
        if (dot > 0 && int.TryParse(label.AsSpan(dot + 1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var gen) && gen > 0)
            return (label[..dot], gen);
        return (label, 0);
    }

    /// <summary>True once tman admitted it; false when it ended first, or the wait ran out.</summary>
    public async Task<bool> WaitAdmittedAsync(FleetHold hold, TimeSpan? timeout, CancellationToken ct)
    {
        var task = hold.Admission.Task;
        if (timeout is { } t)
        {
            var done = await Task.WhenAny(task, Task.Delay(t, _time, ct)).ConfigureAwait(false);
            if (done != task) { ct.ThrowIfCancellationRequested(); return false; }
        }
        return await task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Ends a hold: stops its tman, and tells the machine's tman when it is remote.</summary>
    public FleetHold? Release(string id, string why)
    {
        FleetHold? hold;
        lock (_gate)
        {
            if (!_holds.Remove(id, out hold)) return null;
            if (hold.State == "ended") return hold;
            hold.State = "ended";
            hold.EndedWhy = why;
            Retire(hold.Label);
        }
        Finish(hold);
        return hold;
    }

    /// <summary>Ends every hold of a holder (its process went).</summary>
    public IReadOnlyList<FleetHold> ReleaseHolder(FleetHolder holder, string why)
    {
        List<string> ids;
        lock (_gate) ids = _holds.Values.Where(h => h.Spec.Holder is { } x && x.SameAs(holder)).Select(h => h.Id).ToList();
        return ids.Select(id => Release(id, why)).OfType<FleetHold>().ToList();
    }

    /// <summary>A terminal of this daemon left: its agent slot and the holds it took end.</summary>
    public void OnProcessGone(string processId)
    {
        List<string> ids;
        lock (_gate)
            ids = _holds.Values.Where(h => h.BoundProcessId == processId
                || h.Spec.Holder is { Host: FleetHolder.LocalHost } x && x.ProcessId == processId).Select(h => h.Id).ToList();
        foreach (var id in ids) Release(id, "holder-exited");
    }

    public void Bind(FleetHold hold, string processId)
    {
        lock (_gate) hold.BoundProcessId = processId;
    }

    // ---- handing a booking to another daemon (live upgrade) ----------------------------------------

    /// <summary>How long one <c>tman hold transfer</c> may take.</summary>
    internal static readonly TimeSpan TransferTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The donor: hands an admitted <c>--wait</c> hold to <paramref name="toPid"/> in tman
    /// (<c>tman hold transfer &lt;id&gt; --from &lt;us&gt; --to &lt;pid&gt;</c>) and forgets it here WITHOUT ending it:
    /// the booking never leaves tman's queue, so no waiter can take it between this daemon's exit and the
    /// successor's claim. Not retired either — a retired label tman still lists is ended as a stray. False (the
    /// hold is untouched and still ours) when it is not a local detached hold, the tman cannot transfer, or the
    /// transfer failed; the caller then gives it back as before.
    /// </summary>
    public async Task<bool> TransferAwayAsync(string id, int toPid, CancellationToken ct)
    {
        FleetHold? hold;
        lock (_gate) hold = _holds.GetValueOrDefault(id);
        if (hold is not { State: "held", Detached: true, TmanId: { } tmanId } || !TmanExec.IsPlainWord(tmanId)) return false;
        if (_transportFor(hold.Spec.Machine) is not { ViaSsh: false } transport || !_capsOf(hold.Spec.Machine).HoldTransfer) return false;
        TmanResult r;
        try
        {
            r = await RunTman(transport, ["hold", "transfer", tmanId, "--from", Pid(OwnerPid), "--to", Pid(toPid)], TransferTimeout, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"fleet: handing hold {tmanId} to pid {toPid}: {ex.GetType().Name}");
            return false;
        }
        if (r.ExitCode != 0)
        {
            ServerLog.Log($"fleet: hold {tmanId} was not handed to pid {toPid} (exit {r.ExitCode})");
            return false;
        }
        lock (_gate)
        {
            if (!_holds.Remove(id)) return true;
            hold.State = "ended";
            hold.EndedWhy = "handed-over";
        }
        hold.Expiry?.Dispose();
        hold.Process?.Dispose();
        Changed?.Invoke(hold, "ended");
        return true;
    }

    /// <summary>
    /// The adopter: claims a booking its donor handed it (<see cref="TransferAwayAsync"/>) — or one the donor
    /// could not move before it went, while tman still lists it — with <c>tman hold transfer &lt;id&gt; --to
    /// &lt;us&gt;</c>, which succeeds for a hold already ours as well. Kept under the donor's hold id and booking,
    /// so its <c>bthold</c> label still names it in tman's reports. Null when it is gone (the donor gave it
    /// back, or an older tman), and the caller books the slot again.
    /// </summary>
    public async Task<FleetHold?> ClaimHandedAsync(ReserveSpec spec, string tmanId, string label, CancellationToken ct)
    {
        if (!TmanExec.IsPlainWord(tmanId) || !TmanExec.IsPlainWord(label)) return null;
        if (_transportFor(spec.Machine) is not { ViaSsh: false } transport || !_capsOf(spec.Machine).HoldTransfer) return null;
        TmanResult r;
        try
        {
            r = await RunTman(transport, ["hold", "transfer", tmanId, "--to", Pid(OwnerPid)], TransferTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"fleet: claiming handed hold {tmanId}: {ex.GetType().Name}");
            return null;
        }
        if (r.ExitCode != 0) return null;
        var (id, generation) = ParseLabel(label);
        var hold = new FleetHold
        {
            Id = id,
            Spec = spec,
            QueuedAt = _time.GetUtcNow(),
            State = "held",
            TmanId = tmanId,
            AdmittedAt = _time.GetUtcNow(),
            Detached = true,
            Generation = generation,
            BookedQueue = spec.Queue,
            BookedSlots = spec.Slots,
        };
        lock (_gate)
        {
            // never two records for one booking
            if (_holds.TryGetValue(id, out var known)) return known;
            if (_holds.Count >= MaxHolds)
            {
                // one we cannot keep goes back to tman rather than standing booked for nobody
                _ = EndByIdAsync(transport, tmanId);
                return null;
            }
            _holds[id] = hold;
        }
        hold.Admission.TrySetResult(true);
        Changed?.Invoke(hold, "admitted");
        return hold;
    }

    private static string Pid(int pid) => pid.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// What a machine's tman report says about our holds: its id and place in line, found by the
    /// <c>bthold</c> label every hold carries — the only way to learn them from a tman whose
    /// <c>hold</c> prints no JSON.
    /// </summary>
    /// <param name="capturedAt">When tman printed the report (the poll's start, <see cref="MachinePoll.PolledAt"/>); now when
    /// null. A hold admitted after that is not in it, and its absence says nothing.</param>
    public void ApplyReport(string machine, TmanQueueReport report, DateTimeOffset? capturedAt = null)
    {
        var captured = capturedAt ?? _time.GetUtcNow();
        // A --wait hold lives only in tman's store: when tman no longer lists it, someone ended it there.
        var listed = report.Queues.SelectMany(q => q.Entries)
            .Select(e => e.Labels.GetValueOrDefault("bthold")).OfType<string>().ToHashSet(StringComparer.Ordinal);
        List<string> gone;
        List<string> strays = [];
        lock (_gate)
        {
            // A booking we ended or superseded that tman still lists is ended again, by its tman id: a
            // re-take must never leave two, and a cancel must never leave one.
            foreach (var e in report.Queues.SelectMany(q => q.Entries))
                if (e.State != "exited" && e.Labels.GetValueOrDefault("bthold") is { } label && _retired.TryGetValue(label, out var r)
                    && TmanExec.IsPlainWord(e.Id) && r.Asked.Add(e.Id))
                    strays.Add(e.Id);
            gone = _holds.Values.Where(h => h.Spec.Machine == machine && h.Detached && h.State == "held" && !listed.Contains(h.Label)
                    // Not a report older than the admission: measured from when tman printed it, never from when it is
                    // applied. A poll that ran `tman queue` before the admission and spent its probes and `tman ls` past
                    // ten seconds, or a stale report kept while the machine stopped answering, used to end a live hold
                    // here (tman-ended) and then release its real booking as a stray.
                    && h.AdmittedAt is { } at && captured - at > TimeSpan.FromSeconds(10))
                .Select(h => h.Id).ToList();
        }
        if (strays.Count > 0 && _transportFor(machine) is { } strayTransport)
            foreach (var tmanId in strays)
            {
                ServerLog.Log($"fleet: ending superseded booking {tmanId} on {machine}");
                _ = EndByIdAsync(strayTransport, tmanId);
            }
        foreach (var id in gone)
        {
            FleetHold? hold;
            lock (_gate)
            {
                if (!_holds.Remove(id, out hold)) continue;
                hold.State = "ended";
                hold.EndedWhy = "tman-ended";
                Retire(hold.Label);
            }
            hold.Expiry?.Dispose();
            Changed?.Invoke(hold, "ended");
        }

        foreach (var q in report.Queues)
            foreach (var e in q.Entries)
            {
                if (!e.Labels.TryGetValue("bthold", out var label)) continue;
                var (id, _) = ParseLabel(label);
                FleetHold? hold;
                bool moved;
                lock (_gate)
                {
                    // Only the current booking speaks for the hold: a superseded one's place is not its place.
                    if (!_holds.TryGetValue(id, out hold) || hold.Spec.Machine != machine || hold.State == "ended"
                        || hold.Label != label || hold.Retaking) continue;
                    hold.TmanId ??= e.Id;
                    moved = hold.State == "waiting" && hold.Position != e.Position;
                    if (hold.State == "waiting") hold.Position = e.Position;
                }
                if (moved) Changed?.Invoke(hold, "position");
            }
    }

    private void OnLine(FleetHold hold, int generation, string line)
    {
        var (id, position, admitted, _) = TmanJson.HoldLine(line);
        string? change = null;
        lock (_gate)
        {
            // A superseded booking's process says nothing about the hold.
            if (hold.State == "ended" || hold.Generation != generation) return;
            if (id is not null && TmanExec.IsPlainWord(id)) hold.TmanId ??= id;
            if (admitted && hold.State == "waiting")
            {
                hold.State = "held";
                hold.Position = null;
                hold.AdmittedAt = _time.GetUtcNow();
                change = "admitted";
            }
            else if (position is not null && hold.State == "waiting" && hold.Position != position)
            {
                hold.Position = position;
                change = "position";
            }
        }
        if (change == "admitted") hold.Admission.TrySetResult(true);
        if (change is not null) Changed?.Invoke(hold, change);
    }

    private void OnExited(FleetHold hold, IHoldProcess process, int generation, int exitCode)
    {
        bool ended = false, admittedNow = false;
        lock (_gate)
        {
            // A re-take stopped this booking's process on purpose: the hold lives on in its next one.
            if (hold.State == "ended" || hold.Generation != generation) return;
            if (hold.Detached && exitCode == 0)
            {
                // tman hold --wait exits 0 once admitted; the hold lives on in tman's store.
                if (hold.State == "waiting")
                {
                    hold.State = "held";
                    hold.Position = null;
                    hold.AdmittedAt = _time.GetUtcNow();
                    admittedNow = true;
                }
            }
            else
            {
                hold.EndedWhy = hold.State == "waiting" ? "refused" : "tman-ended";
                hold.State = "ended";
                _holds.Remove(hold.Id);
                Retire(hold.Label);
                ended = true;
            }
        }
        process.Dispose();
        if (admittedNow)
        {
            hold.Admission.TrySetResult(true);
            Changed?.Invoke(hold, "admitted");
        }
        if (!ended) return;
        ServerLog.Log($"fleet: hold {hold.Id} on {hold.Spec.Machine} ended by tman (exit {exitCode})");
        hold.Expiry?.Dispose();
        hold.Admission.TrySetResult(false);
        Changed?.Invoke(hold, "ended");
    }

    private void Finish(FleetHold hold)
    {
        hold.Expiry?.Dispose();
        hold.Admission.TrySetResult(false);
        try { hold.Process?.Stop(); } catch (Exception ex) { ServerLog.Log($"fleet: stopping hold {hold.Id}: {ex.GetType().Name}"); }
        hold.Process?.Dispose();
        // A --wait hold has no process of its own to stop, and a remote hold's tman does not see the ssh
        // session end as its end: either is ended by id.
        if (hold.TmanId is { } tmanId && TmanExec.IsPlainWord(tmanId) && _transportFor(hold.Spec.Machine) is { } transport
            && (hold.Detached || transport.ViaSsh))
            _ = EndByIdAsync(transport, tmanId);
        Changed?.Invoke(hold, "ended");
    }

    /// <summary><c>tman release &lt;id&gt;</c>, else (an older tman) <c>tman kill &lt;id&gt;</c>.</summary>
    private async Task EndByIdAsync(ITmanTransport transport, string tmanId)
    {
        try
        {
            var r = await RunTman(transport, ["release", tmanId], TimeSpan.FromSeconds(15), CancellationToken.None).ConfigureAwait(false);
            if (r.ExitCode != 0)
                await RunTman(transport, ["kill", tmanId, "--reason", "released by BeagleTerm"], TimeSpan.FromSeconds(15), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) { ServerLog.Log($"fleet: ending hold {tmanId} on {transport.Machine}: {ex.GetType().Name}"); }
    }

    /// <summary>
    /// The <c>tman hold</c> argument list for a reservation, degraded to what the machine's tman
    /// supports: a queue it has (else its default queue), <c>--slots</c> where the queue budgets
    /// slots (else a cores + memory cost, which every tman requires), labels as plain words.
    /// </summary>
    internal static List<string> HoldArgs(ReserveSpec spec, string holdId, TmanCaps caps, int? ownerPid, FleetHold? record = null)
    {
        var args = new List<string> { "hold" };
        var queue = spec.Queue is { } q && caps.Queues.Contains(q) ? q : null;
        if (queue is not null) { args.Add("--queue"); args.Add(queue); }
        var slots = queue is not null && caps.SlotQueues.Contains(queue);
        double? cores = spec.Cores;
        long? mem = spec.MemMb;
        if (slots)
        {
            args.Add("--slots");
            args.Add(Math.Clamp(spec.Slots ?? 1, 1, 64).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        else
        {
            var (dc, dm) = DefaultCost(spec.Kind);
            cores ??= dc;
            mem ??= dm;
        }
        if (cores is { } c) { args.Add("--cores"); args.Add(Math.Clamp(c, 0.1, 1024).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)); }
        if (mem is { } m) { args.Add("--mem"); args.Add(Math.Clamp(m, 16, 16L * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture) + "m"); }
        if (ownerPid is { } pid) { args.Add("--pid"); args.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        // Work that is already running (an agent a live upgrade handed over): admitted past the cores and memory budget.
        if (spec.Running && caps.HoldRunning) args.Add("--running");
        void Label(string k, string? v)
        {
            if (Word(v) is { } w) { args.Add("--label"); args.Add(k + "=" + w); }
        }
        Label("kind", spec.Kind);
        Label("agent", spec.AgentLabel);
        Label("parent", spec.Parent);
        // Where the terminal it books was started (host/processId, OriginStamp), so every view can name it while it waits.
        Label(Provenance.OriginStamp.OriginLabel, spec.Origin);
        Label("owner", "beagleterm");
        Label("bthold", holdId);
        if (caps.HoldJson) args.Add("--json");
        // --wait only where the hold has an owner that outlives the tman command: this daemon's pid.
        var detached = caps.HoldWait && caps.HoldJson && ownerPid is not null;
        if (detached) args.Add("--wait");
        if (record is not null)
        {
            record.Detached = detached;
            record.BookedQueue = queue;
            record.BookedSlots = slots ? Math.Clamp(spec.Slots ?? 1, 1, 64) : null;
            record.BookedCores = cores;
            record.BookedMemMb = mem;
        }
        return args;
    }

    /// <summary>A label value as a plain word every shell passes unchanged: other characters become '-'.</summary>
    internal static string? Word(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var sb = new StringBuilder(Math.Min(value.Length, 64));
        foreach (var ch in value.Trim())
        {
            if (sb.Length >= 64) break;
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or ':' or '/' or '@' or '+' ? ch : '-');
        }
        var w = sb.ToString().Trim('-');
        return w.Length == 0 ? null : w;
    }

    /// <summary>The cost a booking of a kind states when the queue has no count budget.</summary>
    internal static (double Cores, long MemMb) DefaultCost(string kind) => kind switch
    {
        "agent" or "subagent" => (0.5, 512),
        "review" or "lint" => (1, 1024),
        "build" or "test" or "e2e" => (2, 2048),
        _ => (1, 1024),
    };

    public void Dispose()
    {
        foreach (var h in List()) Release(h.Id, "daemon-exit");
    }
}

/// <summary>What a machine's tman supports, as last probed.</summary>
internal sealed record TmanCaps(
    string State,                       // ok | no-tman | unreachable | unknown
    IReadOnlySet<string> Queues,
    IReadOnlySet<string> SlotQueues,
    bool HoldJson,
    bool Watch,
    bool HoldWait = false,
    bool HoldRunning = false,
    bool HoldTransfer = false,
    bool RunService = false,
    bool RunSize = false,
    bool Restart = false,
    bool Recycle = false)
{
    public bool HasTman => State == "ok";
    public static readonly TmanCaps Unknown = new("unknown", new HashSet<string>(), new HashSet<string>(), false, false);
    public static readonly TmanCaps NoTman = new("no-tman", new HashSet<string>(), new HashSet<string>(), false, false);

    public static TmanCaps From(TmanQueueReport report, bool holdJson, bool watch, bool holdWait = false, bool holdRunning = false,
        bool holdTransfer = false, bool runService = false, bool runSize = false) => new("ok",
        report.Queues.Select(q => q.Name).ToHashSet(StringComparer.Ordinal),
        report.Queues.Where(q => q.Budget.Slots is not null).Select(q => q.Name).ToHashSet(StringComparer.Ordinal),
        holdJson, watch, holdWait, holdRunning, holdTransfer, runService, runSize,
        // A version that restarts also stops politely; both are said, never read from its version.
        Restart: report.Features?.Contains("restart") == true && report.Features.Contains("stop-grace"),
        Recycle: report.Features?.Contains("recycle") == true);
}

/// <summary>Starts <c>tman hold</c> as a real child process, reading both of its streams line by line.</summary>
internal sealed class ProcessHoldLauncher : IHoldLauncher
{
    public IHoldProcess? Start(string file, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, Action<string> onLine)
    {
        if (!FleetToolGate.Allows(file, args)) return null;
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(file))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // Home, where it ran when the daemon did: the daemon's own directory is / (LaunchDirectory.ForDaemon).
            WorkingDirectory = BeagleTerm.Utilities.LaunchDirectory.ForChildren(),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;
        try
        {
            var p = Process.Start(psi);
            return p is null ? null : new Held(p, onLine);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return null;
        }
    }

    private sealed class Held : IHoldProcess
    {
        private readonly Process _p;
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Held(Process p, Action<string> onLine)
        {
            _p = p;
            p.EnableRaisingEvents = true;
            p.OutputDataReceived += (_, e) => { if (e.Data is { } d) onLine(d); };
            p.ErrorDataReceived += (_, e) => { if (e.Data is { } d) onLine(d); };
            p.Exited += (_, _) =>
            {
                int code;
                try { code = p.ExitCode; } catch (InvalidOperationException) { code = -1; }
                _exited.TrySetResult(code);
            };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (p.HasExited) _exited.TrySetResult(p.ExitCode);
        }

        public Task<int> Exited => _exited.Task;

        public void Stop()
        {
            try { if (!_p.HasExited) _p.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        }

        public void Dispose()
        {
            try { _p.Dispose(); } catch (InvalidOperationException) { }
        }
    }
}
