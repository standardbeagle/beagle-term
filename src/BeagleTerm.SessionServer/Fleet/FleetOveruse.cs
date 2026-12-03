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
}

/// <summary>A question for the user. <see cref="OwnerProcessId"/> is the terminal it is shown on, or <see cref="FleetOveruse.WindowOwner"/>.</summary>
internal sealed record OveruseQuestion(string Id, string OwnerProcessId, string Title, string Markdown, IReadOnlyList<OveruseChoice> Choices);

internal sealed record OveruseChoice(string Id, string Label, string Style);

/// <summary>
/// The detection rule, in one place. A tman run is over its booking when the cores it MEASURABLY keeps busy
/// exceed <see cref="Threshold"/> — the larger of booked × <see cref="Factor"/>, booked + <see cref="Slack"/>
/// and <see cref="Floor"/> — on every observation for at least <see cref="SustainFor"/>, across at least
/// <see cref="MinObservations"/> polls. The measure is the run's MEAN over the interval between two polls
/// (tman's <c>cpuSeconds</c> delta over the elapsed time), and only for a run seen once so far tman's
/// <c>currentCores</c> (a 1-second sample, which a compile burst can spike). An episode ends after
/// <see cref="EndAfter"/> observations in a row at or under the threshold, or when the run is gone.
/// </summary>
internal static class OveruseRule
{
    /// <summary>Proportional headroom: a capped tool still overshoots a little (the compiler server, GC threads).</summary>
    internal const double Factor = 1.5;
    /// <summary>Absolute headroom, so a 1-core booking is not flagged for 1.6 cores.</summary>
    internal const double Slack = 1.0;
    /// <summary>What a run booked at 0 cores is measured against.</summary>
    internal const double Floor = 1.5;
    internal const int MinObservations = 2;
    internal const int EndAfter = 2;
    /// <summary>Restore, link and test-discovery phases burst for well under this; a tool running uncapped does not stop.</summary>
    internal static readonly TimeSpan SustainFor = TimeSpan.FromMinutes(3);
    /// <summary>The shortest interval a cpu delta is trusted over.</summary>
    internal static readonly TimeSpan MinMeanSpan = TimeSpan.FromSeconds(10);

    /// <summary>Machine-wide load nobody booked counts as large from this many cores, or a quarter of the machine.</summary>
    internal const double UnattributedFloor = 4;
    internal const double UnattributedShare = 0.25;

    public static double Threshold(double booked) => Math.Max(Math.Max(booked * Factor, booked + Slack), Floor);

    public static double UnattributedThreshold(double? capacityCores) =>
        Math.Max(UnattributedFloor, (capacityCores ?? 0) * UnattributedShare);

    /// <summary>A running tman run (not a hold, a reservation, or an agents-queue slot).</summary>
    public static bool Eligible(FleetAllocationWire a) =>
        a.Source == "tman" && !a.Hold && a.State == "running"
        && !string.Equals(a.Queue, FleetAllocations.AgentsQueue, StringComparison.Ordinal)
        && a.Kind is not ("agent" or "subagent");
}

/// <summary>One subject's measurements: a run's cores, or a machine's unattributed load.</summary>
internal sealed class OveruseMeter
{
    internal enum Change { None, Start, End }

    public DateTimeOffset? LastAt { get; private set; }
    private double? _lastCpu;
    private DateTimeOffset? _overSince;
    private int _overCount, _underCount;

    public double? Measured { get; private set; }
    /// <summary>A streak over the threshold is open (the machine is worth polling at full rate).</summary>
    public bool Suspect => _overSince is not null;

    /// <summary>One poll's reading at <paramref name="at"/>. A poll already seen changes nothing.</summary>
    public Change Observe(DateTimeOffset at, double? cpuSeconds, double? sample, double threshold, bool inEpisode)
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
        if (measured is not { } m) return Change.None;
        Measured = Math.Round(m, 1);

        if (m > threshold)
        {
            _overSince ??= spanStart;
            _overCount++;
            _underCount = 0;
            return !inEpisode && at - _overSince.Value >= OveruseRule.SustainFor && _overCount >= OveruseRule.MinObservations
                ? Change.Start : Change.None;
        }
        _overSince = null;
        _overCount = 0;
        if (!inEpisode) return Change.None;
        return ++_underCount >= OveruseRule.EndAfter ? Change.End : Change.None;
    }
}

/// <summary>
/// The fleet's over-use check (docs/features/fleet-allocation.md, "Over-use"). On the aggregating daemon it
/// reads the snapshot every <see cref="TickEvery"/>, measures every running tman run against what it booked
/// (<see cref="OveruseRule"/>), and runs one EPISODE per offence: the terminal that started the run is told,
/// as user input (typed when it is idle; else its mailbox now and one typed nudge when it next goes idle),
/// and if the run is still over <see cref="EscalateAfter"/> later — or nobody can be told — the user is
/// asked in the window whether to cancel it or leave it. The user's answer ends the episode's actions; a
/// run that drops back under re-arms. Load nobody booked (tman's <c>unattributed</c>) has no one to tell,
/// so a large, sustained amount of it is a note to the user, once per episode.
/// </summary>
internal sealed class FleetOveruse : IDisposable
{
    internal static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(5);
    /// <summary>How long the agent has to fix it before the user is asked.</summary>
    internal static readonly TimeSpan EscalateAfter = TimeSpan.FromMinutes(5);
    /// <summary>How often a machine with a suspect run is polled (its own interval may be the idle 5 minutes).</summary>
    internal static readonly TimeSpan SuspectPollEvery = FleetAllocations.RemoteInterval;

    [Events.DaemonEventType]
    internal const string EventType = "fleet.overuse";
    internal const string QuestionIdPrefix = "beagle-overuse-";
    /// <summary>The owner of a question no terminal of this daemon can carry: the Fleet panel shows it.</summary>
    internal const string WindowOwner = "fleet-overuse";
    internal const string SenderName = "BeagleTerm fleet";
    internal const string CancelChoice = "cancel";
    internal const string LeaveChoice = "leave";
    internal const string OkChoice = "ok";

    /// <summary><c>BEAGLE_FLEET_OVERUSE=off</c> switches the check off.</summary>
    internal static bool EnabledByEnvironment =>
        !string.Equals(Environment.GetEnvironmentVariable("BEAGLE_FLEET_OVERUSE"), "off", StringComparison.OrdinalIgnoreCase);

    private readonly IFleetOveruseHost _host;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, OveruseMeter> _meters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Episode> _episodes = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _ticking = new(1, 1);
    private readonly ITimer? _timer;
    private long _seq;

    internal sealed class Episode
    {
        public required string Key { get; init; }
        public required string Machine { get; init; }
        public string? RunId { get; init; }          // null: the machine's unattributed load
        public string? Name { get; init; }
        public double Booked { get; init; }
        public double Threshold { get; init; }
        public double Measured { get; set; }
        public required DateTimeOffset Since { get; init; }
        public string? Owner { get; set; }
        public string OwnerHow { get; set; } = "none";
        public string? OwnerName { get; set; }
        public bool Told { get; set; }
        public DateTimeOffset? ToldAt { get; set; }
        public bool NudgePending { get; set; }
        public bool Typed { get; set; }
        public string? QuestionId { get; set; }
        public string? QuestionOwner { get; set; }
        public bool Asked { get; set; }
        public string? Decision { get; set; }        // cancel | leave
        public bool Busy { get; set; }              // an action is in flight

        public string Stage => Decision switch
        {
            CancelChoice => "cancelling",
            LeaveChoice => "left",
            _ => Asked ? "asked" : Told ? "told" : "started",
        };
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
            foreach (var run in snap.Allocations.Where(a => string.Equals(a.Machine, machine.Name, StringComparison.OrdinalIgnoreCase) && OveruseRule.Eligible(a)))
            {
                var key = machine.Name + "/" + run.Id;
                seen.Add(key);
                var meter = _meters.TryGetValue(key, out var mt) ? mt : _meters[key] = new OveruseMeter();
                var booked = run.Cores ?? 0;
                var threshold = OveruseRule.Threshold(booked);
                _episodes.TryGetValue(key, out var ep);
                var change = meter.Observe(at, run.CpuSeconds, run.CurrentCores, threshold, ep is not null);
                if (ep is not null && meter.Measured is { } m) ep.Measured = m;
                if (change == OveruseMeter.Change.Start)
                {
                    ep = new Episode
                    {
                        Key = key, Machine = machine.Name, RunId = run.Id, Name = run.Name ?? run.Program ?? run.Id,
                        Booked = booked, Threshold = threshold, Measured = meter.Measured ?? 0, Since = now,
                    };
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
                    ep = new Episode { Key = key, Machine = machine.Name, Threshold = threshold, Measured = meter.Measured ?? 0, Since = now };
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
    }

    private void Begin(Episode ep, FleetSnapshotWire snap)
    {
        if (ep.RunId is { } runId && snap.Allocations.FirstOrDefault(a => a.Id == runId
                && string.Equals(a.Machine, ep.Machine, StringComparison.OrdinalIgnoreCase)) is { } run)
        {
            var (owner, how) = ResolveOwner(run, snap.Agents, LocalMachineOf(snap), pid => _host.ActivityOf(pid) is not null);
            ep.Owner = owner;
            ep.OwnerHow = how;
            ep.OwnerName = owner is null ? null : snap.Agents.FirstOrDefault(a => a.ProcessId == owner)?.Name;
        }
        var what = ep.RunId is null
            ? $"{ep.Machine}: {Cores(ep.Measured)} cores busy outside any tman run (large from {Cores(ep.Threshold)})"
            : $"{ep.Machine}/{ep.RunId} ({ep.Name}) booked {Cores(ep.Booked)} cores, measured {Cores(ep.Measured)} (threshold {Cores(ep.Threshold)}); owner {ep.Owner ?? "none"} by {ep.OwnerHow}";
        ServerLog.Log($"fleet.overuse: started {what}");
        Announce(ep, "started");
    }

    private void End(Episode ep)
    {
        if (ep.QuestionId is { } q && ep.QuestionOwner is { } qo && ep.Decision is null) _host.Withdraw(qo, q);
        ServerLog.Log($"fleet.overuse: ended {ep.Machine}/{ep.RunId ?? "unattributed"} after {(_time.GetUtcNow() - ep.Since).TotalMinutes:0.#}m stage={ep.Stage}");
        Announce(ep, "ended");
    }

    /// <summary>One episode's next step: tell its terminal, nudge it once it is idle, or ask the user.</summary>
    private async Task AdvanceAsync(Episode ep, FleetSnapshotWire snap, DateTimeOffset now, CancellationToken ct)
    {
        if (ep.Decision is not null || ep.Busy) return;
        ep.Busy = true;
        try
        {
            if (ep.Owner is { } owner && !ep.Asked)
            {
                var activity = _host.ActivityOf(owner);
                if (activity is null)
                {
                    // The terminal went: nobody is left to tell, so the user is asked now.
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
                    return;
                }
                else if (ep.NudgePending && !ep.Typed && activity == ActivityClassifier.Idle)
                {
                    if (await _host.SendAsync(owner, Nudge(ep, now), typed: true, ct).ConfigureAwait(false))
                    {
                        ep.NudgePending = false;
                        ep.Typed = true;
                        Announce(ep, "nudged", new { mode = "typed" });
                    }
                }
            }
            if (!ep.Asked && (ep.Owner is null || ep.ToldAt is { } told && now - told >= EscalateAfter)) Ask(ep, snap, now);
        }
        finally { ep.Busy = false; }
    }

    private void Ask(Episode ep, FleetSnapshotWire snap, DateTimeOffset now)
    {
        var id = QuestionIdPrefix + Interlocked.Increment(ref _seq).ToString(CultureInfo.InvariantCulture);
        var owner = ep.Owner ?? WindowOwner;
        var question = ep.RunId is null
            ? new OveruseQuestion(id, owner, $"{Cores(ep.Measured)} cores busy on {ep.Machine} outside any booking",
                MachineNote(ep, now), [new(OkChoice, "OK", "primary")])
            : new OveruseQuestion(id, owner, $"A run is using more cores than it booked on {ep.Machine}",
                UserNote(ep, snap, now), [new(CancelChoice, "Cancel the run", "danger"), new(LeaveChoice, "Leave it", "primary")]);
        ep.Asked = true; // once per episode, whether or not the window took it
        if (!_host.Ask(question))
        {
            ServerLog.Log($"fleet.overuse: could not ask about {ep.Machine}/{ep.RunId ?? "unattributed"} (surface refused)");
            return;
        }
        ep.QuestionId = id;
        ep.QuestionOwner = owner;
        ServerLog.Log($"fleet.overuse: asked {id} about {ep.Machine}/{ep.RunId ?? "unattributed"} on {owner}");
        Announce(ep, "asked");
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
            if (choice is not (null or CancelChoice or LeaveChoice or OkChoice)) return false;
            if (choice == CancelChoice && ep.RunId is null) return false;
            ep.Decision = choice == CancelChoice ? CancelChoice : LeaveChoice;
        }
        _host.Withdraw(ownerProcessId, questionId);
        ServerLog.Log($"fleet.overuse: {questionId} answered {(choice ?? "dismissed")} for {ep.Machine}/{ep.RunId ?? "unattributed"}");
        if (ep.Decision == CancelChoice) _ = CancelAsync(ep);
        else Announce(ep, "left");
        return true;
    }

    private async Task CancelAsync(Episode ep)
    {
        bool ok;
        try { ok = await _host.CancelRunAsync(ep.Machine, ep.RunId!, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"fleet.overuse: cancel failed: {ex.GetType().Name}"); ok = false; }
        ServerLog.Log($"fleet.overuse: cancel of {ep.Machine}/{ep.RunId} {(ok ? "sent" : "failed")}");
        Announce(ep, ok ? "cancelled" : "cancel-failed");
    }

    // ---- owner -------------------------------------------------------------------------------------

    /// <summary>
    /// The terminal of THIS daemon that started a run: its <c>btproc</c> label (the terminal's
    /// <c>BEAGLE_PROCESS_ID</c>, which fleet-run stamps), else the owner the snapshot already knows (a
    /// launcher-started run, <c>btop</c>), else the agent terminal whose Claude session is the run's
    /// (<c>session</c> label, else tman's <c>agentSession</c>), else the one agent terminal whose name is the
    /// run's <c>agent</c> / <c>parent</c> label. Ambiguity is no answer.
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

    /// <summary>The note the agent gets. One line (typed delivery flattens it anyway); names the fix.</summary>
    internal static string AgentNote(Episode ep, DateTimeOffset now)
    {
        var n = CapOf(ep.Booked);
        var m = Math.Max(n + 1, (int)Math.Ceiling(ep.Measured));
        return $"Your tman run '{ep.Name}' ({ep.RunId}) on {ep.Machine} booked {Cores(ep.Booked)} cores but has kept {Cores(ep.Measured)} busy for "
            + $"{Minutes(ep, now)}, starving other work on that machine. Hold it to its booking: cap the tool to $FLEET_RUN_CORES ({n}) "
            + $"(dotnet -m:{n} / DOTNET_PROCESSOR_COUNT={n}, xunit maxParallelThreads={n}, vitest --maxWorkers={n}, cargo -j {n}, go -p {n}) "
            + $"and run it again, or re-run it with fleet-run --cores {m}; if you cannot, cancel it (beaglectl fleet cancel {ep.RunId} --machine {ep.Machine}). "
            + "If nothing changes the user will be asked whether to cancel it.";
    }

    internal static string Nudge(Episode ep, DateTimeOffset now) =>
        $"Your tman run '{ep.Name}' on {ep.Machine} is using {Cores(ep.Measured)} cores but booked {Cores(ep.Booked)}; "
        + "what to do is in your BeagleTerm mailbox (beaglectl msg recv).";

    internal static string UserNote(Episode ep, FleetSnapshotWire snap, DateTimeOffset now)
    {
        var lines = new List<string>
        {
            $"**{Md(ep.Name)}** (tman run `{Md(ep.RunId)}`) on **{Md(ep.Machine)}** booked **{Cores(ep.Booked)} cores** and has kept "
            + $"**{Cores(ep.Measured)}** busy for {Minutes(ep, now)}, which slows everything else on {Md(ep.Machine)}.",
        };
        lines.Add(ep.Owner is null
            ? "No terminal of this BeagleTerm started it, so nobody has been told."
            : ep.Typed
                ? $"Its terminal ({Md(ep.OwnerName ?? "agent")}) was told {Ago(ep, now)} and the run is still over."
                : $"Its terminal ({Md(ep.OwnerName ?? "agent")}) was sent a note {Ago(ep, now)}, but has stayed busy and the run is still over.");
        if (Unattributed(snap, ep.Machine) is { } un && un.Cores >= OveruseRule.UnattributedThreshold(un.Capacity))
            lines.Add($"Also on {Md(ep.Machine)}: {Cores(un.Cores)} cores busy outside any tman run.");
        lines.Add("Cancel the run, or leave it to finish.");
        return string.Join("\n\n", lines);
    }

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
    private static string Ago(Episode ep, DateTimeOffset now) => ep.ToldAt is { } t ? MinutesOf(now - t) + " ago" : "earlier";

    internal static string Cores(double c) => c.ToString("0.#", CultureInfo.InvariantCulture);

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
            machine = ep.Machine,
            runId = ep.RunId,
            name = ep.Name,
            booked = ep.RunId is null ? (double?)null : ep.Booked,
            measured = ep.Measured,
            threshold = ep.Threshold,
            since = ep.Since.ToUnixTimeMilliseconds(),
            owner = ep.Owner,
            ownerHow = ep.OwnerHow,
            questionId = ep.QuestionId,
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
                e => e.Key, e => new FleetOveruseWire(e.Since.ToUnixTimeMilliseconds(), e.Booked, e.Measured, e.Stage, e.Owner),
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
