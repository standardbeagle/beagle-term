using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>Who is looking at the fleet: nobody, a visible window that shows its lines among other things, or someone with the fleet open.</summary>
internal enum FleetAttention { Nobody, Passing, Watching }

/// <summary>
/// Fleet allocation on one daemon (docs/features/fleet-allocation.md). On EVERY daemon: its own
/// host's tman (a poller), the holds it supervises (<see cref="FleetHolds"/>), the agent-slot gate
/// in front of agent terminals, and the queue wrap for launcher-started commands. On the daemon that
/// owns the lease table (the local daemon beside the window) also the aggregator: the inventory's
/// machines polled, merged into one <c>FleetSnapshot</c> with leases, holds and agent terminals, and
/// pushed to subscribers as <c>fleet.allocationChanged</c> at most once a second.
/// </summary>
internal sealed partial class FleetAllocations : IDisposable
{
    internal static readonly TimeSpan LocalInterval = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan RemoteInterval = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan PushEvery = TimeSpan.FromSeconds(1);
    /// <summary>A daemon that does not aggregate only needs its tman's capabilities for the gate.</summary>
    internal static readonly TimeSpan IdleLocalInterval = TimeSpan.FromSeconds(60);
    /// <summary>
    /// How often another machine is asked while a window shows the fleet's lines, or while it has work nobody looks at: the first
    /// sight of a run over its booking is at most this late, and from then on the over-use check asks every
    /// <see cref="FleetOveruse.SuspectPollEvery"/> itself.
    /// </summary>
    internal static readonly TimeSpan PassingInterval = TimeSpan.FromSeconds(60);
    /// <summary>How long a snapshot read counts as someone looking. A window in use reads every 30 seconds.</summary>
    internal static readonly TimeSpan InterestWindow = TimeSpan.FromMinutes(2);
    private long _passingTicks;
    private long _watchingTicks;

    /// <summary>
    /// Who is looking at the fleet, as the reads of the last two minutes say. A subscription does not: a window holds one for as
    /// long as it runs, hidden or not. Model: tests/Statewalk/models/checked/fleet-poll-cadence.kdl.
    /// </summary>
    internal FleetAttention Attention
    {
        get
        {
            var since = _time.GetUtcNow().UtcTicks - InterestWindow.Ticks;
            return Interlocked.Read(ref _watchingTicks) > since ? FleetAttention.Watching
                : Interlocked.Read(ref _passingTicks) > since ? FleetAttention.Passing
                : FleetAttention.Nobody;
        }
    }

    /// <summary>Someone looked. A look that asks for more than the pollers last went by wakes them: whoever opens the fleet is not left with a wait begun before.</summary>
    private void NoteInterest(bool watching = true)
    {
        var before = Attention;
        Interlocked.Exchange(ref (watching ? ref _watchingTicks : ref _passingTicks), _time.GetUtcNow().UtcTicks);
        if (Attention > before) foreach (var p in _pollers.Values.Distinct()) p.Wake();
    }

    /// <summary>
    /// How long another machine is left alone after a poll. Over a connection a window holds, asking costs a message: every
    /// 15 seconds while a window is in use, else once a minute. Otherwise it starts ssh, which on Windows is a new process and a new
    /// connection each time: every 15 seconds only while someone has the fleet open.
    /// <para>The daemon reads the polls too, window or not: the over-use check, the holds, the wait and stalled notices. So only
    /// a machine with nothing on it (<paramref name="work"/> false) gets the long wait, and that one is shorter than every
    /// grace a check gives a machine that says nothing (<see cref="FleetOveruse.UnreachableGrace"/>, <see cref="FleetOveruse.SnapshotLag"/>).</para>
    /// </summary>
    internal static TimeSpan RemoteWait(FleetAttention attention, bool held, bool work) => attention switch
    {
        FleetAttention.Watching => RemoteInterval,
        FleetAttention.Passing => held ? RemoteInterval : PassingInterval,
        _ => held || work ? PassingInterval : FleetMachinePoller.IdleInterval,
    };

    /// <summary>Whether a machine has something a check reads: anything its tman listed last, or a hold this daemon took there.</summary>
    private bool HasWork(string machine) =>
        _pollers.TryGetValue(machine, out var p) && p.Last.HasWork
        || Holds?.List().Any(h => h.State != "ended" && string.Equals(h.Spec.Machine, machine, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>Asks a window for one read of a machine it holds a connection to (<see cref="FleetHostRead"/>); null where no window can be asked.</summary>
    internal Func<string, string, IReadOnlyList<int>?, CancellationToken, Task<WindowRequests.Answer?>>? AskWindow { get; set; }
    internal const string AgentsQueue = "agents";

    private readonly TimeProvider _time;
    private readonly object _gate = new();
    // Machine name → its poller. Concurrent: the inventory is read in the background while the gate reads it.
    private readonly ConcurrentDictionary<string, FleetMachinePoller> _pollers = new(StringComparer.OrdinalIgnoreCase);
    // The machines the snapshot shows, in inventory order (a renamed local poller keeps its old name above as an alias).
    private volatile IReadOnlyList<FleetMachineSpec> _specs = [];
    private readonly ConcurrentDictionary<string, (Func<string, Task> Send, bool Steps)> _subscribers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _sessions = new(StringComparer.Ordinal); // process id → Claude session id
    private readonly ConcurrentDictionary<string, string> _wrapped = new(StringComparer.Ordinal);  // btop label → process id
    private readonly ITimer? _push;
    private readonly FleetSnapshotLog _log = new();
    private int _dirty;
    private string? _inventoryProblem;
    private int _noTmanSaid;

    public FleetHolds Holds { get; }

    /// <summary>What each polled machine had in use, recently (only the aggregator records it).</summary>
    internal FleetUsageHistory Usage { get; } = new();

    /// <summary>
    /// The history of every machine's builds, tests and CI (FleetRunCollector, FleetRunHistory): only the aggregator
    /// keeps it, read from each machine's tman records on the back of its polls. Null on any other daemon.
    /// </summary>
    internal FleetRunCollector? Runs { get; }

    /// <summary>
    /// Where the aggregator keeps the run history: beside the lease table's resources, in this instance's data
    /// directory, so an E2E or dev instance keeps its own. Bounded (FleetRunHistory, FleetRunHistoryFile).
    /// </summary>
    internal static string DefaultRunHistoryPath => Path.Combine(BeagleTerm.Utilities.BeagleTermPaths.DataDirectory, "fleet-run-history.json");

    /// <summary>
    /// The user's <see cref="FleetFixer"/>, in this instance's data directory, so that no dev or E2E instance starts it; null in a test that
    /// drives its own polls.
    /// </summary>
    internal string? FixerPath { get; }

    /// <summary>The name of this daemon's own machine in the snapshot (its inventory name once the inventory is read).</summary>
    public string LocalMachine => _localMachine;
    private volatile string _localMachine;

    /// <summary>Whether this daemon aggregates the fleet: the window's local daemon (not the lease-table owner when the inventory names a hub).</summary>
    public bool Aggregates { get; }

    /// <summary>Done once the inventory has been read and its machines' pollers made.</summary>
    internal Task InventoryLoaded { get; }

    /// <summary>Sources of the facts only the server can give; set by it.</summary>
    internal Func<IReadOnlyList<FleetLeaseView>> Leases { get; set; } = () => [];
    /// <summary>Those of <see cref="Leases"/> known to be current: what may be judged, not only shown.</summary>
    internal Func<IReadOnlyList<FleetLeaseView>> CurrentLeases { get; set; } = () => [];
    internal Func<IReadOnlyList<FleetResource>> Resources { get; set; } = () => [];
    internal Func<IReadOnlyList<FleetAgentFact>> Agents { get; set; } = () => [];

    /// <summary>Marks the runs using well over their booking (<see cref="FleetOveruse.Annotate"/>); set by the server.</summary>
    internal Func<FleetSnapshotWire, FleetSnapshotWire>? Annotate { get; set; }

    private FleetOveruse? _overuse;
    private IDisposable? _overuseQuestions;

    /// <summary>
    /// Starts the over-use check (docs/features/fleet-allocation.md, "Over-use") on the aggregating daemon — only
    /// it sees every machine. With <c>fleet-overuse "off"</c> nothing new is taken up. It marks the snapshot's runs
    /// (<see cref="Annotate"/>) and answers its own questions through the surfaces' generic daemon-question
    /// registry; this, not the server, is what knows the check exists. Ended by <see cref="Dispose"/>.
    /// </summary>
    internal void StartOveruseCheck(ProcessRpcHandler processes, MessageRpcHandler messages,
        Surfaces.SurfaceRpcHandler surfaces, Events.EventBus? bus)
    {
        if (!Aggregates || AwayRuns is not null) return;
        var host = new FleetOveruseHost(this, processes, messages, surfaces.Store, bus);
        AwayRuns = new FleetAwayRuns(Poller, host.Ask, host.Withdraw, _time, look: LookAtRuns);
        _lostQuestions = surfaces.RegisterDaemonQuestions(FleetAwayRuns.QuestionIdPrefix, AwayRuns.TryAnswer);
        _diskNotices = new FleetDiskNotices(new FleetDiskNoticesHost(this, host), null, _time);
        _diskQuestions = surfaces.RegisterDaemonQuestions(FleetDiskNotices.QuestionIdPrefix, _diskNotices.TryAnswer);
        if (_overuse is not null) return;
        var overuse = new FleetOveruse(host);
        _overuseQuestions = surfaces.RegisterDaemonQuestions(FleetOveruse.QuestionIdPrefix, overuse.TryAnswer);
        UseOveruse(overuse);
        // Leases that look stuck (docs/features/fleet-leases.md): only this daemon sees both the leases and what runs on their machines.
        var stuck = new FleetStuckLeases(new FleetStuckLeasesHost(this, processes, host, messages), _time);
        _stuckLeaseQuestions = surfaces.RegisterDaemonQuestions(FleetStuckLeases.QuestionIdPrefix, stuck.TryAnswer);
        UseStuckLeases(stuck);
    }

    /// <summary>A process of this computer whose owner could not be proven, for the state review's list; kept only where the fleet is aggregated.</summary>
    internal void NoteUnproven(int pid, string name, string reason) => _overuse?.FlagUnproven(pid, name, reason);

    /// <summary>Something on this computer's disk that could not be proven to be left over, or could not be removed; as <see cref="NoteUnproven"/>.</summary>
    internal void NoteUnprovenLeftover(string path, string reason) => _overuse?.FlagUnprovenLeftover(path, reason);

    /// <summary>
    /// Makes <paramref name="overuse"/> this daemon's over-use check: it marks the snapshot, and agents' replies
    /// (<c>fleet.overuseReply</c>) go to it. <see cref="StartOveruseCheck"/> builds one on the daemon's own host; the
    /// statewalk driver (tests/Statewalk/fleet) builds one on a fake tman and a test clock.
    /// </summary>
    internal void UseOveruse(FleetOveruse overuse)
    {
        AddAnnotation(overuse.Annotate);
        _overuse = overuse;
    }

    /// <summary>Adds a snapshot annotation after the ones already set.</summary>
    internal void AddAnnotation(Func<FleetSnapshotWire, FleetSnapshotWire> annotate)
    {
        var before = Annotate;
        Annotate = before is null ? annotate : s => annotate(before(s));
    }

    /// <summary>The runs of machines that do not answer, on the aggregating daemon once started.</summary>
    internal FleetAwayRuns? AwayRuns { get; set; }
    private IDisposable? _lostQuestions;
    private FleetDiskNotices? _diskNotices;
    private IDisposable? _diskQuestions;

    private FleetStuckLeases? _stuckLeases;
    private IDisposable? _stuckLeaseQuestions;

    /// <summary>The check for leases that look stuck, on the aggregating daemon once started (its agents' replies go to it).</summary>
    internal FleetStuckLeases? StuckLeases => _stuckLeases;

    internal void UseStuckLeases(FleetStuckLeases check)
    {
        AddAnnotation(check.Annotate);
        _stuckLeases = check;
    }

    private IDisposable? _provenance;

    /// <summary>Core's provenance, once <see cref="StartProvenance"/> has run: the over-use check traces a run's agent with it.</summary>
    internal Provenance.ProvenanceRpcHandler? ProvenanceHandler { get; private set; }

    /// <summary>The over-use check, on the aggregating daemon once started (its agents' replies go to it).</summary>
    internal FleetOveruse? Overuse => _overuse;

    /// <summary>
    /// Registers the inventory's machines and tman runs with core's provenance (<see cref="FleetProvenanceSource"/>),
    /// and on the aggregating daemon marks every run with where it came from (<see cref="FleetOrigins"/>).
    /// </summary>
    internal void StartProvenance(Provenance.ProvenanceRpcHandler provenance)
    {
        if (_provenance is not null) return;
        _provenance = provenance.RegisterSource(new FleetProvenanceSource(this));
        ProvenanceHandler = provenance;
        if (!Aggregates) return;
        // relayed: the source reads every machine this daemon polls, so a run it cannot find is not the window's to find.
        UseOrigins(new FleetOrigins(async (machine, id, ct) =>
            (await provenance.OfAsync(machine, null, id, relayed: true, ct).ConfigureAwait(false)).Answer, MarkDirty, _time));
    }

    /// <summary>Where the runs came from, on the aggregating daemon once its provenance has started.</summary>
    internal FleetOrigins? Origins { get; private set; }

    internal void UseOrigins(FleetOrigins origins)
    {
        Origins = origins;
        AddAnnotation(origins.Annotate);
    }

    /// <summary>A hold changed (queued/admitted/position/ended): the bus event; set by the handler.</summary>
    internal Action<FleetHold, string>? HoldChanged { get; set; }

    /// <summary>Whether the agent gate is on (<c>fleet-gate "off"</c> turns it off).</summary>
    internal static bool GateEnabled => Settings.ServerSettings.Current.FleetGate;

    /// <summary>Whether launcher-started commands run under <c>tman run</c> (<c>fleet-wrap "off"</c> turns it off).</summary>
    internal static bool WrapEnabled => Settings.ServerSettings.Current.FleetWrap;

    private readonly Func<FleetMachineSpec, ITmanTransport?> _transportOf;
    private readonly bool _startPolling;

    /// <param name="aggregates">True on the window's local daemon.</param>
    /// <param name="inventoryPath">The machine inventory; null reads none (only this host).</param>
    /// <param name="startPolling">False for tests that drive polls themselves; the inventory is then read at once.</param>
    /// <param name="isMe">Whether an ssh destination is this machine; by address when null (<see cref="FleetLocality"/>).</param>
    public FleetAllocations(bool aggregates, string? inventoryPath, IHoldLauncher? launcher = null,
        Func<FleetMachineSpec, ITmanTransport?>? transportOf = null, TimeProvider? time = null, bool startPolling = true,
        string? localName = null, Func<string, bool>? isMe = null, string? runHistoryPath = null)
    {
        _time = time ?? TimeProvider.System;
        Aggregates = aggregates;
        // The run history is kept on disk only by a real daemon: a test that drives its own polls passes a path or keeps it in memory.
        FixerPath = startPolling ? Path.Combine(BeagleTerm.Utilities.BeagleTermPaths.DataDirectory, FleetFixer.FileName) : null;
        var historyPath = runHistoryPath ?? (startPolling ? DefaultRunHistoryPath : null);
        if (aggregates) Runs = new FleetRunCollector(historyPath is null ? null : new FleetRunHistoryFile(historyPath), _time) 
        {
            // One that is off by design, or has no tman, has no runs to miss.
            Expected = () => _specs.Where(s => Poller(s.Name)?.Last.State is not ("asleep" or "no-tman")).Select(s => s.Name).ToList(),
            HostsNow = () => FleetHostNow.Of(LastPolls(), _time.GetUtcNow()),
        };
        _startPolling = startPolling;
        _transportOf = transportOf ?? DefaultTransport;
        var name = localName ?? FleetInventory.HostOfName(Environment.MachineName);
        var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

        // This host first, at once: the gate needs it before any inventory is read.
        var self = FleetInventory.Load("", name, os).Machines[0];
        _localMachine = self.Name;
        AddPoller(self);
        _specs = [self];

        Holds = new FleetHolds(launcher ?? new ProcessHoldLauncher(),
            m => _pollers.TryGetValue(m, out var p) ? p.Transport : null,
            m => _pollers.TryGetValue(m, out var p) ? p.Last.Caps : TmanCaps.Unknown, _time)
        {
            Changed = (h, what) =>
            {
                if (what is "queued" or "admitted" or "ended" or "retaken" && _pollers.TryGetValue(h.Spec.Machine, out var p)) p.Wake();
                HoldChanged?.Invoke(h, what);
                MarkDirty();
            },
        };
        if (startPolling) _pollers[self.Name].Start();

        if (aggregates && inventoryPath is not null)
        {
            _inventory = new InventorySource(inventoryPath, name, os, isMe);
            // Off the daemon's start: deciding which entry is this machine runs `ssh -G` and name lookups.
            InventoryLoaded = startPolling ? Task.Run(() => RefreshInventory(force: true)) : Task.CompletedTask;
            if (!startPolling) RefreshInventory(force: true);
        }
        else InventoryLoaded = Task.CompletedTask;
        if (aggregates) _push = _time.CreateTimer(_ => PushTick(), null, PushEvery, PushEvery);
    }

    /// <summary>
    /// What a surface this daemon has no poller for reports: unreachable, saying why — the inventory's own
    /// reason, else that its reach is not one this daemon has (a WSL distro of another Windows host).
    /// </summary>
    internal static MachinePoll Unpolled(FleetMachineSpec spec) => new("unreachable",
        spec.Unreachable ?? (spec.Reach == "wsl" ? "a WSL distro is reachable only from its own Windows host" : "this daemon has no way to reach it"),
        null, null, null, TmanCaps.Unknown with { State = "unreachable" });

    /// <summary>The machines the snapshot shows (this host alone until the inventory is read).</summary>
    internal IReadOnlyList<FleetMachineSpec> Machines => _specs;

    /// <summary>A machine's spec as the inventory reads now.</summary>
    private FleetMachineSpec? SpecOf(string machine) =>
        _specs.FirstOrDefault(s => string.Equals(s.Name, machine, StringComparison.OrdinalIgnoreCase));

    private FleetMachinePoller? AddPoller(FleetMachineSpec spec)
    {
        ITmanTransport? transport;
        try { transport = _transportOf(spec); }
        catch (ArgumentException) { transport = null; }
        if (transport is null) return null;
        var poller = NewPoller(transport, spec);
        return _pollers.TryAdd(spec.Name, poller) ? poller : null;
    }

    private FleetMachinePoller NewPoller(ITmanTransport transport, FleetMachineSpec spec)
    {
        FleetMachinePoller? poller = null;
        var interval = spec.Reach != "local" ? RemoteInterval : Aggregates ? LocalInterval : IdleLocalInterval;
        var held = HeldUriOf(spec) is { } uri
            ? new FleetHostReader(uri, (u, what, pids, ct) => AskWindow is { } ask ? ask(u, what, pids, ct) : Task.FromResult<WindowRequests.Answer?>(null), _time)
            : null;
        var windowsOverSsh = spec.Reach != "local" && FleetDisk.IsWindows(spec);
        var readDisk = _startPolling && spec.ReadsDisk ? FleetDisk.ReaderFor(transport, spec) : null;
        poller = new FleetMachinePoller(transport, interval, _time)
        {
            // Free disk is read by a real daemon only: a test that drives its own polls sets its own reader.
            ReadDisk = readDisk is null || held is null ? readDisk : ct => FleetDisk.HeldOrDirectAsync(held.DiskAsync, readDisk, FleetDisk.IsWindows(spec), ct),
            DiskGoodFor = windowsOverSsh ? FleetMachinePoller.WindowsDiskEvery : FleetMachinePoller.DiskEvery,
            DiskAfterPoll = windowsOverSsh,
            Held = held,
            // A Windows surface has no POSIX shell and no /proc: its runs' processes are not read.
            ReadsChains = !FleetDisk.IsWindows(spec),
            HostMode = spec.WakesIn is null ? null : ct => HostModeAsync(spec, ct),
            WakesIn = spec.WakesIn,
            HostName = spec.Host,
            WaitNow = spec.Reach == "local" ? null : () => RemoteWait(Attention, held?.Held == true, HasWork(spec.Name)),
            Watched = () => Attention == FleetAttention.Watching,
            Polled = p =>
            {
                if (!Aggregates) return;
                AwayRuns?.Take(spec.Name, () => poller!.Last);
                if (Usage.Record(spec.Name, p)) MarkDirty();
                if (_startPolling) Runs?.OnPolled(SpecOf(spec.Name) ?? spec, transport, p);
            },
            Changed = () =>
            {
                if (poller!.Last is { Queue: { } report } last) Holds?.ApplyReport(spec.Name, report, last.PolledAt);
                MarkDirty();
            },
        };
        return poller;
    }

    /// <summary>Test seam: how another program is run on a machine.</summary>
    internal Func<ITmanTransport, string, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<TmanResult>> RunProgram { get; set; } = TmanExec.RunProgramAsync;

    /// <summary>
    /// The mode a two-mode host is in, as its always-on WSL surface says (<c>~/.config/fleet/host-mode</c>, which the mode switch
    /// writes and fleet-run reads by the same rule: anything but <c>linux</c> is <c>windows</c>). Null when nobody could say.
    /// </summary>
    private async Task<string?> HostModeAsync(FleetMachineSpec spec, CancellationToken ct)
    {
        var keeper = _specs.FirstOrDefault(s => s.WakesIn is null && s.Os == "linux" && s.Surface == "wsl"
            && string.Equals(s.Host, spec.Host, StringComparison.OrdinalIgnoreCase));
        if (keeper is null || Poller(keeper.Name) is not { } poller) return null;
        var r = await RunProgram(poller.Transport, "cat", [BeagleTerm.Utilities.BeagleTermPaths.FleetHostModeFile], FleetMachinePoller.CallTimeout, ct).ConfigureAwait(false);
        if (r.TimedOut || r.StartFailed) return null;
        if (r.ExitCode == 0) return r.Stdout.Trim() == "linux" ? "linux" : "windows";
        // No marker is a host never switched. Any other failure says nothing of the mode, and a runner is not called asleep on it.
        return r.ExitCode == 1 && r.Stderr.Contains("No such file", StringComparison.Ordinal) ? "windows" : null;
    }

    /// <summary>The URI a window would be connected to this machine by; null for this computer and a Windows surface, which runs no session server to ask.</summary>
    internal static string? HeldUriOf(FleetMachineSpec spec) => spec.Reach switch
    {
        _ when string.Equals(spec.Os, "windows", StringComparison.OrdinalIgnoreCase) => null,
        "ssh" when spec.Ssh is { } target => "workspace://" + target,
        "wsl" when spec.Wsl is { } distro => "wsl://" + distro,
        _ => null,
    };

    private static ITmanTransport? DefaultTransport(FleetMachineSpec spec) => spec.Reach switch
    {
        "local" => new LocalTmanTransport(spec.Name),
        "ssh" when spec.Ssh is { } target => new SshTmanTransport(spec.Name, target, string.Equals(spec.Os, "windows", StringComparison.OrdinalIgnoreCase)),
        "wsl" when spec.Wsl is { } distro && OperatingSystem.IsWindows() => new WslTmanTransport(spec.Name, distro),
        _ => null,
    };

    internal FleetMachinePoller? Poller(string machine) => _pollers.GetValueOrDefault(machine);
    internal IReadOnlyCollection<FleetMachinePoller> Pollers => _pollers.Values.Distinct().ToList();

    /// <summary>Whether a machine is one this daemon can reach.</summary>
    public bool Knows(string machine) => _pollers.ContainsKey(machine);

    /// <summary>The Claude session a terminal of this daemon reported (via a reservation it made).</summary>
    public void LearnSession(string processId, string? agentSession)
    {
        if (string.IsNullOrEmpty(agentSession) || agentSession.Length > 128 || !TmanExec.IsPlainWord(agentSession)) return;
        if (_sessions.Count > 4096 && !_sessions.ContainsKey(processId)) return;
        _sessions[processId] = agentSession;
        MarkDirty();
    }

    public void OnProcessGone(string processId)
    {
        _sessions.TryRemove(processId, out _);
        ForgetSlotToBook(processId);
        ForgetRest(processId);
        foreach (var (k, v) in _wrapped) if (v == processId) _wrapped.TryRemove(k, out _);
        Holds.OnProcessGone(processId);
        MarkDirty();
    }

    public void MarkDirty() => Interlocked.Exchange(ref _dirty, 1);

    // ---- the snapshot -----------------------------------------------------------------------------

    /// <summary>The current snapshot; <c>rev</c> moves whenever its content (the clock aside) does.</summary>
    public FleetSnapshotWire Snapshot()
    {
        NoteInterest();
        lock (_gate) return Current();
    }

    /// <summary>Builds a snapshot for its annotations alone: nobody is looking, so it neither counts as interest nor makes a revision.</summary>
    internal void LookAtRuns()
    {
        lock (_gate) Build(_log.Rev);
    }

    // Under _gate.
    private FleetSnapshotWire Current()
    {
        var (snap, content) = Build(_log.Rev);
        if (_log.Take(content)) Interlocked.Exchange(ref _dirty, 1);
        return snap with { Rev = _log.Rev };
    }

    /// <summary>
    /// What a reader that holds <paramref name="since"/> of this daemon's revisions still needs: the steps after it, or the whole
    /// snapshot when the log does not reach back to it, it is another daemon's, or the reader does not take steps.
    /// </summary>
    /// <param name="watching">Whether the reader has the fleet open; false for a window that shows its lines in passing.</param>
    /// <param name="looking">False for a window nobody has touched for a while: it is answered, and counts as nobody looking.</param>
    public object SnapshotSince(long? since, string? instanceId, bool watching = true, bool looking = true)
    {
        if (looking) NoteInterest(watching);
        lock (_gate)
        {
            var snap = Current();
            return since is { } rev && instanceId == snap.InstanceId && StepsSince(rev, snap) is { } steps ? steps : snap;
        }
    }

    // Under _gate.
    private FleetStepsWire? StepsSince(long rev, FleetSnapshotWire snap) =>
        _log.Since(rev) is { } steps ? new FleetStepsWire(snap.InstanceId, rev, snap.Rev, steps, FleetClockWire.Of(snap)) : null;

    /// <summary>The bars a machine's free disk is held to: those of a host BeagleTerm measures itself (<c>BEAGLE_DISK_*</c>).</summary>
    private static BeagleTerm.SessionServer.Capabilities.HostHealthThresholds DiskThresholds => Settings.ServerSettings.Current.Health;

    private List<(FleetMachineSpec Spec, MachinePoll Poll)> LastPolls() =>
        _specs.Select(s => (s, _pollers.TryGetValue(s.Name, out var p) ? p.Last : Unpolled(s))).ToList();

    internal (FleetSnapshotWire Snapshot, byte[] Content) Build(long rev)
    {
        var machines = LastPolls();
        var agents = Agents().Select(a => a.AgentSession is null && _sessions.TryGetValue(a.ProcessId, out var s) ? a with { AgentSession = s } : a).ToList();
        var facts = new FleetFacts(SessionServer.InstanceId, _time.GetUtcNow(), LocalMachine, machines,
            Aggregates ? Leases() : [], Aggregates ? Resources() : [], Holds.List(), agents,
            new Dictionary<string, string>(_wrapped), _inventoryProblem, Aggregates ? Usage : null, DiskThresholds: DiskThresholds);
        var snap = FleetAggregator.Build(facts, rev);
        if (Annotate is { } annotate) snap = annotate(snap);
        // After the origins: only what was started from here is kept.
        if (AwayRuns is { } away) snap = away.Annotate(snap);
        // What changed, without the clock: the poll times, the usage readings' times and the snapshot's own move every
        // poll, and counting them pushed the whole snapshot to every window on each poll of a fleet doing nothing.
        // The revision itself is left out too: with it in, every new revision was a change, and so made the next one.
        var content = JsonSerializer.SerializeToUtf8Bytes(snap with
        {
            Rev = 0,
            At = 0,
            Machines = snap.Machines.Select(m => m with { PolledAt = null }).ToList(),
            Usage = snap.Usage is { } u ? u with { Hosts = Clockless(u.Hosts), Machines = Clockless(u.Machines) } : null,
        }, JsonRpcProtocol.SerializerOptions);
        return (snap, content);
    }

    private static List<FleetUsageSeriesWire> Clockless(List<FleetUsageSeriesWire> series) =>
        series.Select(s => s with { NowAt = null }).ToList();

    /// <param name="steps">The subscriber takes steps (<see cref="FleetStepsWire"/>); one that does not say so is sent whole snapshots.</param>
    public bool Subscribe(string clientId, Func<string, Task> send, bool steps = false)
    {
        if (_subscribers.Count >= 64 && !_subscribers.ContainsKey(clientId)) return false;
        _subscribers[clientId] = (send, steps);
        return true;
    }

    public void Unsubscribe(string clientId) => _subscribers.TryRemove(clientId, out _);

    /// <summary>
    /// The push timer's tick. Nothing it reads may end the daemon: an exception out of a timer callback ends the
    /// process and every terminal in it. A push that failed stays due, so the next tick sends it.
    /// </summary>
    private void PushTick()
    {
        try
        {
            PushIfChanged();
            CheckInventory();
            _pushFailing = false;
        }
        catch (Exception ex)
        {
            MarkDirty();
            // Once per run of failures: this ticks every second.
            if (!_pushFailing) ServerLog.Log($"fleet: the allocation push failed and is tried again: {ex}");
            _pushFailing = true;
        }
    }

    private volatile bool _pushFailing;

    /// <summary>Once a second at most, when anything changed: the steps since the last push to every subscriber that takes them, the snapshot to the rest.</summary>
    internal void PushIfChanged()
    {
        if (Interlocked.Exchange(ref _dirty, 0) == 0 || _subscribers.IsEmpty) return;
        FleetSnapshotWire snap;
        FleetStepsWire? steps;
        lock (_gate)
        {
            snap = Current();
            if (snap.Rev == _pushedRev) return;
            steps = StepsSince(_pushedRev, snap);
            _pushedRev = snap.Rev;
        }
        string? stepsLine = null, wholeLine = null;
        foreach (var (id, (send, takesSteps)) in _subscribers)
        {
            var line = takesSteps && steps is not null
                ? stepsLine ??= JsonRpcProtocol.SerializeNotification("fleet.allocationChanged", steps)
                : wholeLine ??= JsonRpcProtocol.SerializeNotification("fleet.allocationChanged", new { rev = snap.Rev, snapshot = snap });
            Task sent;
            try { sent = send(line); }
            catch (Exception) { _subscribers.TryRemove(id, out _); continue; }
            _ = sent.ContinueWith(t => { if (t.IsFaulted) _subscribers.TryRemove(id, out _); }, TaskScheduler.Default);
        }
    }

    private long _pushedRev;

    // ---- enforcement ------------------------------------------------------------------------------

    /// <summary>What the gate decided for an agent terminal.</summary>
    /// <param name="Why">For a refusal, how the wait ended (the hold's end: <c>cancelled-by-user</c>, <c>expired</c>, …).</param>
    internal sealed record GateOutcome(bool Start, FleetHold? Hold, string? Note, string? Refusal, string? Why = null);

    /// <summary>The gate's note for a user-started terminal: it started without waiting for its booked slot.</summary>
    internal const string UserStartsAtOnce = "user-starts-at-once";

    /// <summary>
    /// The agent-slot gate (contract: Enforcement inside BeagleTerm). Takes a hold in this host's
    /// <c>agents</c> queue BEFORE the agent program starts and waits for tman's admission, telling
    /// <paramref name="onWaiting"/> its place while it waits. No tman on this host → starts at once
    /// and says so once (the machine reads <c>no-tman</c>). A hold tman refused (no such queue on an
    /// older tman, a bad label) also starts at once: the gate must never be what stops the user's
    /// work. Cancelled — the requesting client went, or the user cancelled the waiting allocation —
    /// → does not start.
    /// <para>
    /// While it waits the gate also watches for room tman is not acting on (<see cref="SlotRetakePolicy"/>):
    /// a waiter of a tman that judges it against the budget it started with is re-taken — booked anew
    /// under the same id — once the queue has had room for it, in arrival order, past the grace.
    /// <paramref name="onWaiting"/> is told each re-take (its second argument: <c>slots-added</c>,
    /// <c>room</c>, <c>retry</c>), so the window can say what happened.
    /// </para>
    /// </summary>
    /// <param name="waits">False for a terminal the user started from the window (<see cref="SpawnAdmission"/>): its hold
    /// is booked all the same, so the queue counts it, but the program starts at once — the cap is for agent-launched
    /// work, never between the user and their own terminal. The hold stays in tman's line until a slot frees.</param>
    /// <param name="origin">The <c>host/processId</c> the terminal was started from, put on the hold as its
    /// <c>origin</c> label.</param>
    public async Task<GateOutcome> AdmitAgentAsync(string program, string? agentLabel, string? parent, FleetHolder? holder,
        Func<FleetHold, string?, Task>? onWaiting, CancellationToken ct, bool waits = true, string? origin = null)
    {
        if (!GateEnabled) return new GateOutcome(true, null, null, null);
        var poller = Poller(LocalMachine);
        if (poller is null) return new GateOutcome(true, null, null, null);
        var caps = poller.Last.Caps;
        if (caps.State == "unknown") caps = (await poller.PollOnceAsync(ct).ConfigureAwait(false)).Caps;
        if (!caps.HasTman)
        {
            if (Interlocked.Exchange(ref _noTmanSaid, 1) == 0)
                ServerLog.Log($"fleet: no tman on {LocalMachine}; agent terminals start without an agent slot");
            return new GateOutcome(true, null, "no-tman", null);
        }
        var spec = new ReserveSpec(LocalMachine, AgentsQueue, "agent", Slots: 1, Holder: holder, Program: program,
            AgentLabel: agentLabel ?? program, Parent: parent, Reason: "agent terminal", Origin: origin);
        // Read before the booking: slots added before the first look at the queue are still slots added during the wait.
        var before = poller.Last;
        var (hold, error) = Holds.Start(spec);
        if (hold is null)
        {
            ServerLog.Log($"fleet: agent slot for {program} not taken ({error}); starting without one");
            return new GateOutcome(true, null, error, null);
        }
        if (!waits)
        {
            ServerLog.Log($"fleet: {program} started by the user starts now; its agent slot {hold.Id} is booked and admitted when one frees");
            return new GateOutcome(true, hold, UserStartsAtOnce, null);
        }
        // Wait for admission, reporting the place in line as it moves (from tman's JSON, else its queue report).
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reporter = Task.Run(async () =>
        {
            int? said = -1;
            var first = true;
            var seenGeneration = 0;
            var policy = new SlotRetakePolicy(before.State == "ok" ? before.Queue?.Queue(QueueOf(hold))?.Budget.Slots : null);
            // A moment for tman to admit at once: a free slot shows no "waiting" at all.
            try { await Task.Delay(TimeSpan.FromMilliseconds(750), _time, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            while (!cts.IsCancellationRequested && hold.State == "waiting")
            {
                if (!first && poller.Last is { Queue: { } report } last)
                {
                    Holds.ApplyReport(LocalMachine, report, last.PolledAt);
                    // Only a fresh report can show room: a stale one (the machine stopped answering) is kept for its place alone.
                    if (last.State == "ok" && hold.Generation == seenGeneration
                        && policy.Observe(SlotRoom.For(report, QueueOf(hold), hold.Label), _time.GetUtcNow()) is { } why)
                    {
                        ServerLog.Log($"fleet: {LocalMachine}'s {QueueOf(hold)} queue has had room for waiting slot {hold.Id} past {SlotRetakePolicy.Grace.TotalSeconds:0}s; re-taking it ({why})");
                        if (await Holds.RetakeAsync(hold.Id, why).ConfigureAwait(false)) policy.Retaken(_time.GetUtcNow(), auto: true);
                    }
                }
                string? retaken = null;
                if (hold.Generation != seenGeneration)
                {
                    // Re-taken (here, or by a Retry): said once, with the reason, and judged afresh from now.
                    seenGeneration = hold.Generation;
                    retaken = hold.RetakenWhy;
                    if (retaken == "retry") policy.Retaken(_time.GetUtcNow(), auto: false);
                }
                if (onWaiting is not null && (first || hold.Position != said || retaken is not null))
                {
                    said = hold.Position;
                    try { await onWaiting(hold, retaken).ConfigureAwait(false); } catch (Exception) { /* the client went */ }
                }
                first = false;
                poller.Wake();
                try { await Task.Delay(TimeSpan.FromSeconds(2), _time, cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }, CancellationToken.None);
        bool admitted;
        try
        {
            admitted = await Holds.WaitAdmittedAsync(hold, null, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Holds.Release(hold.Id, "cancelled");
            cts.Cancel();
            return new GateOutcome(false, null, null, "cancelled");
        }
        finally { cts.Cancel(); }
        if (admitted) return new GateOutcome(true, hold, null, null);
        // Ended before admission: by the user's cancel (fleet.cancel), or refused by tman.
        if (hold.EndedWhy is "cancelled" or "cancelled-by-user" or "released-by-user" or "released" or "expired" or "holder-exited")
            return new GateOutcome(false, null, null, "cancelled", hold.EndedWhy);
        ServerLog.Log($"fleet: tman did not admit the agent slot for {program} ({hold.EndedWhy}); starting without one");
        return new GateOutcome(true, null, hold.EndedWhy, null);
    }

    /// <summary>The tman queue a hold was booked in: its own, else tman's default queue.</summary>
    internal static string QueueOf(FleetHold hold) => hold.BookedQueue ?? "default";

    /// <summary>What <see cref="RetryAsync"/> did: re-took the hold, or why not (with the room it saw).</summary>
    internal sealed record RetryOutcome(bool Retaken, string Why, SlotRoom? Room);

    /// <summary>
    /// "Retry now" on a waiting hold (<c>fleet.retry</c>): the same re-take the gate makes on its own,
    /// without the grace. The machine is polled at once and the hold re-taken only when that report
    /// has room for it and everyone ahead of it — a re-take goes to the back of tman's line, so one
    /// without room would only lose its place; then the answer says so (<c>no-room</c>) and the place
    /// is kept.
    /// </summary>
    public async Task<RetryOutcome> RetryAsync(string id, CancellationToken ct)
    {
        var hold = Holds.Get(id);
        if (hold is null) return new RetryOutcome(false, "not-found", null);
        if (hold.State != "waiting") return new RetryOutcome(false, "not-waiting", null);
        var poller = Poller(hold.Spec.Machine);
        if (poller is null) return new RetryOutcome(false, "unknown", null);
        var poll = await poller.PollOnceAsync(ct).ConfigureAwait(false);
        if (poll is not { State: "ok", Queue: { } report }) return new RetryOutcome(false, "unreachable", null);
        Holds.ApplyReport(hold.Spec.Machine, report, poll.PolledAt);
        var room = SlotRoom.For(report, QueueOf(hold), hold.Label);
        if (!room.Fits) return new RetryOutcome(false, room.State == "full" ? "no-room" : room.State, room);
        var retaken = await Holds.RetakeAsync(id, "retry").ConfigureAwait(false);
        return new RetryOutcome(retaken, retaken ? "retry" : "not-waiting", room);
    }

    /// <summary>
    /// The booking floor of a long-lived launch (<see cref="LaunchBooking"/>, <see cref="WrapForQueue"/>). tman books 1 core for a command it has no
    /// history of; a static server measured 10.7 CPU-seconds over 28 hours (about 0.0001 core) and 20 MB at its peak, and
    /// held a core of a 2-core queue all that time. tman raises the floor from its own measurement of the command, so a
    /// dev server that really rebuilds books what it uses.
    /// </summary>
    internal const string ServerCores = "0.05";
    internal const string ServerMemMb = "64";
    internal const string NoLimit = "3650d";

    /// <summary>
    /// A launcher-started command (op start, a template run, a Checks rerun) as it runs under tman:
    /// <c>tman run --label kind=… --label owner=beagleterm --label btop=… -- cmd args</c>, or null to
    /// run it as given (no tman here, the wrap is off, or the command's work is booked elsewhere —
    /// <see cref="BookedElsewhere"/>). The caller binds <paramref name="token"/> to the process after the spawn.
    /// </summary>
    public (string Command, string[] Args, string Kind, string? Queue)? WrapForQueue(string command, string[]? args, string? statedKind,
        string? agentLabel, string? token, bool longLived = false, LaunchBooking.Service? service = null)
    {
        if (!WrapEnabled) return null;
        var program = ActivityClassifier.ProgramName(command)?.ToLowerInvariant();
        if (program is null || BookedElsewhere(command, args)) return null;
        var caps = Poller(LocalMachine)?.Last.Caps;
        if (caps is not { HasTman: true }) return null;
        var kind = statedKind is not null && FleetKinds.All.Contains(statedKind) ? statedKind : FleetKinds.Infer(program, args);
        var queue = kind is "agent" or "subagent" && caps.Queues.Contains(AgentsQueue) ? AgentsQueue : null;
        var wrapped = new List<string> { "run" };
        if (queue is not null) { wrapped.Add("--queue"); wrapped.Add(queue); }
        wrapped.Add("--label"); wrapped.Add("kind=" + kind);
        wrapped.Add("--label"); wrapped.Add("owner=beagleterm");
        if (FleetHolds.Word(agentLabel) is { } a) { wrapped.Add("--label"); wrapped.Add("agent=" + a); }
        if (FleetHolds.Word(token) is { } t) { wrapped.Add("--label"); wrapped.Add("btop=" + t); }
        if (longLived)
        {
            var restarts = service?.Restart is not null && FleetServiceRuns.CanRestart(caps);
            // What the supervisor keeps running has no end and may be silent for days. Unsaid, tman ends a run that is quiet for
            // 30 minutes, or at the time limit the .tman.kdl of its folder sets for builds; it has no word for "no limit".
            if (service is not null) wrapped.AddRange(["--max-time", NoLimit, "--stall", NoLimit]);
            // Never ends, idle most of its life (LaunchBooking): booked like a hold, at a floor tman raises from what it measures.
            if (caps.RunService) wrapped.Add("--service");
            if (caps.RunSize)
            {
                wrapped.Add("--cores");
                wrapped.Add(service?.Cores is { } c ? c.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : ServerCores);
                wrapped.Add("--mem");
                wrapped.Add(service?.MemoryMb is { } m ? m.ToString(System.Globalization.CultureInfo.InvariantCulture) : ServerMemMb);
            }
            // One copy under a stable name: --replace ends one an earlier server left running under tman.
            if (service is not null) { wrapped.Add("--name"); wrapped.Add(service.RunName(BeagleTerm.Utilities.BeagleTermPaths.InstanceName)); if (!restarts) wrapped.Add("--replace"); }
            if (restarts) wrapped.AddRange(["--restart", service!.Restart!, "--stop-grace", FleetServiceRuns.StopGrace]);
            if (service?.Recycle is { } recycle && FleetServiceRuns.CanRecycle(caps)) wrapped.AddRange(recycle.Flags());
        }
        wrapped.Add("--");
        wrapped.Add(command);
        if (args is not null) wrapped.AddRange(args);
        return (TmanExec.LocalTman, wrapped.ToArray(), kind, queue);
    }

    /// <summary>The programs that book their own work: tman books it here under its own run, fleet-run and bt-e2e book it on
    /// a runner and only wait for it here.</summary>
    private static readonly HashSet<string> BookingClients = new(StringComparer.Ordinal) { "tman", "fleet-run", "bt-e2e" };

    /// <summary>Shell words that do no work of their own: what a launch script wraps around a client (cd to the checkout, keep
    /// the exit code, say it). A command made only of these and assignments costs nothing to book.</summary>
    private static readonly HashSet<string> NoWork = new(StringComparer.Ordinal)
    {
        "cd", "echo", "printf", "exit", "true", "false", ":", "export", "test", "[", "set", "unset", "return",
    };

    private static readonly HashSet<string> Shells = new(StringComparer.Ordinal) { "sh", "bash", "dash", "zsh", "ksh" };

    /// <summary>
    /// Whether a launched command's work is booked somewhere else, so booking it here as well would hold a core of this
    /// machine's queue for a process that only waits: a booking client itself (tman, fleet-run, bt-e2e), or a shell
    /// <c>-c</c> script whose every command is one of those or a no-work shell word, with at least one client. This is
    /// decided from the command alone and errs towards booking: a script file, a command substitution (it runs HERE,
    /// before the client sees its output), a quote that does not close, or any other program makes it a local run.
    /// 2026-12-21: <c>bash -c "fleet-run …"</c> from <c>bctl op start</c> held a core of the hub's 2-core default queue
    /// while its fleet-run waited for a runner, and the next such op waited behind it.
    /// <c>env NAME=value …</c> is what it starts (its options are not read: booked). 2026-12-25: a fleet-run started through
    /// it was wrapped, and the folder's max-time ended it after 28 minutes in a runner's queue.
    /// </summary>
    internal static bool BookedElsewhere(string command, IReadOnlyList<string>? args)
    {
        var program = ActivityClassifier.ProgramName(command)?.ToLowerInvariant();
        if (program is null) return false;
        if (BookingClients.Contains(program)) return true;
        if (program == "env" && args is not null)
        {
            var e = 0;
            while (e < args.Count && IsAssignment(args[e])) e++;
            return e < args.Count && BookedElsewhere(args[e], args.Skip(e + 1).ToArray());
        }
        if (!Shells.Contains(program) || args is null) return false;
        var i = 0;
        while (i < args.Count && args[i].StartsWith('-') && !IsCommandFlag(args[i])) i++;
        if (i >= args.Count || !IsCommandFlag(args[i]) || i + 1 >= args.Count) return false;
        return ScriptOnlyStartsClients(args[i + 1]);

        // -c, or a flag cluster ending in c (-lc, -ec)
        static bool IsCommandFlag(string a) => a.Length >= 2 && a[0] == '-' && a[1] != '-' && a.EndsWith('c');
    }

    /// <summary>Every simple command of the script is a booking client or a no-work word, and one is a client.</summary>
    internal static bool ScriptOnlyStartsClients(string script)
    {
        if (script.Length > 16 * 1024) return false;
        var commands = SplitCommands(script);
        if (commands is null) return false;
        var client = false;
        foreach (var words in commands)
        {
            var w = 0;
            while (w < words.Count && (IsAssignment(words[w]) || words[w] is "exec" or "time" or "command" or "env")) w++;
            if (w >= words.Count) continue;                              // only assignments: rc=$?
            var name = words[w];
            var slash = name.LastIndexOf('/');
            if (slash >= 0) name = name[(slash + 1)..];
            if (BookingClients.Contains(name)) client = true;
            else if (!NoWork.Contains(name)) return false;
        }
        return client;
    }

    private static bool IsAssignment(string word)
    {
        var eq = word.IndexOf('=');
        return eq > 0 && word[..eq].All(c => char.IsAsciiLetterOrDigit(c) || c == '_') && !char.IsAsciiDigit(word[0]);
    }

    /// <summary>
    /// The simple commands of a script as their words, quote-aware: separators (<c>; &amp; | ( ) { }</c>, newline) split
    /// commands only outside quotes, and a redirection's target is dropped. Null when the script does something this cannot
    /// see through: a command substitution or backquote outside single quotes, or a quote left open.
    /// </summary>
    private static List<List<string>>? SplitCommands(string script)
    {
        var commands = new List<List<string>>();
        var words = new List<string>();
        var word = new System.Text.StringBuilder();
        var inWord = false;
        var dropNext = false;
        void EndWord()
        {
            if (!inWord) return;
            if (dropNext) dropNext = false; else words.Add(word.ToString());
            word.Clear();
            inWord = false;
        }
        void EndCommand()
        {
            EndWord();
            if (words.Count > 0) commands.Add(words);
            words = [];
        }
        for (var i = 0; i < script.Length; i++)
        {
            var c = script[i];
            switch (c)
            {
                case '\'':
                    var close = script.IndexOf('\'', i + 1);
                    if (close < 0) return null;
                    word.Append(script, i + 1, close - i - 1);
                    inWord = true;
                    i = close;
                    break;
                case '"':
                    i++;
                    for (; i < script.Length && script[i] != '"'; i++)
                    {
                        if (script[i] == '\\' && i + 1 < script.Length) { word.Append(script[++i]); continue; }
                        if (script[i] == '`' || (script[i] == '$' && i + 1 < script.Length && script[i + 1] == '(')) return null;
                        word.Append(script[i]);
                    }
                    if (i >= script.Length) return null;
                    inWord = true;
                    break;
                case '\\':
                    if (i + 1 < script.Length) word.Append(script[++i]);
                    inWord = true;
                    break;
                case '`':
                    return null;
                case '$' when i + 1 < script.Length && script[i + 1] == '(':
                    return null;
                case ';' or '&' or '|' or '(' or ')' or '{' or '}' or '\n':
                    EndCommand();
                    break;
                case '<' or '>':
                    // a redirection: its target is a file, not a command word ("2>&1" has none)
                    EndWord();
                    while (i + 1 < script.Length && script[i + 1] is '>' or '<') i++;
                    if (i + 1 < script.Length && script[i + 1] == '&') { i++; while (i + 1 < script.Length && char.IsAsciiDigit(script[i + 1])) i++; }
                    else dropNext = true;
                    break;
                case ' ' or '\t':
                    EndWord();
                    break;
                default:
                    word.Append(c);
                    inWord = true;
                    break;
            }
        }
        EndCommand();
        return commands;
    }

    public void BindWrapped(string token, string processId)
    {
        if (_wrapped.Count < 4096) _wrapped[token] = processId;
        MarkDirty();
    }

    public void Dispose()
    {
        _restTimer?.Dispose();
        _lostQuestions?.Dispose();
        AwayRuns?.Dispose();
        _diskQuestions?.Dispose();
        _diskNotices?.Dispose();
        _overuseQuestions?.Dispose();
        _provenance?.Dispose();
        _overuse?.Dispose();
        _stuckLeaseQuestions?.Dispose();
        _stuckLeases?.Dispose();
        Runs?.Dispose();
        _push?.Dispose();
        Holds.Dispose();
        foreach (var p in _pollers.Values.Distinct()) p.Dispose();
        // Not disposed: a background load may still hold it, and an undisposed SemaphoreSlim with no waiters holds nothing.
    }
}
