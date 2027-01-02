using System.Diagnostics;
using System.ComponentModel;
using BeagleTerm.SessionServer.Provenance;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>What one machine looked like at its last poll.</summary>
internal sealed record MachinePoll(
    string State,                          // ok | stale | unreachable | asleep | no-tman | unknown
    string? Error,
    DateTimeOffset? PolledAt,
    TmanQueueReport? Queue,
    IReadOnlyList<TmanEntry>? Runs,
    TmanCaps Caps,
    // The free space of its home filesystem, read every FleetMachinePoller.DiskEvery; null when not known.
    FleetDiskReading? Disk = null,
    // While it does not answer (stale, unreachable): the first poll in a row that got no report, and the last that got one (null
    // when this daemon never had one). PolledAt is the last time it was ASKED, which says nothing about how long it has been gone.
    DateTimeOffset? DownSince = null,
    DateTimeOffset? AnsweredAt = null,
    // How far the machine's clock is ahead of ours (behind: negative); zero within ClockTolerance. The times above are corrected by it.
    TimeSpan ClockAhead = default,
    // No report came, though the machine is there: it turned the sign-in away, or what it sent is not a report.
    bool Answers = false)
{
    /// <summary>
    /// Whether tman lists a run there that has not ended, running or waiting. A hold is not one: a standing hold (a container's)
    /// would keep the machine on the short wait for as long as it stands.
    /// </summary>
    public bool HasWork => Queue?.Queues.Any(q => q.Entries.Any(IsRun)) == true || Runs?.Any(IsRun) == true;

    private static bool IsRun(TmanEntry e) => e.State != "exited" && !e.Hold;

    public static readonly MachinePoll Never = new("unknown", null, null, null, null, TmanCaps.Unknown);
}

/// <summary>
/// Polls one machine's tman: <c>tman queue --json</c> and <c>tman ls --json</c>, each a bounded call.
/// Locally it prefers <c>tman watch --json</c> (a change stream) as its wake-up, and polls on a slow
/// timer as the safety net; remotely it polls (an SSH-carried watch is optional in the contract and
/// not done here). A machine that stops answering keeps its last report marked <c>stale</c> for two
/// intervals, then reads <c>unreachable</c>; one whose shell has no tman reads <c>no-tman</c>.
/// </summary>
internal sealed class FleetMachinePoller : IDisposable
{
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(TmanExec.ConnectTimeoutSeconds + 10);
    internal static readonly TimeSpan CapsEvery = TimeSpan.FromMinutes(5);

    /// <summary>How often the machine's free disk is read (<see cref="FleetDisk"/>): a disk fills over minutes, not seconds.</summary>
    internal static readonly TimeSpan DiskEvery = TimeSpan.FromMinutes(2);

    /// <summary>The same on a Windows machine over ssh, where each read starts a PowerShell beside whatever is tested there.</summary>
    internal static readonly TimeSpan WindowsDiskEvery = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long this machine's reading is good for; a read that failed is tried again after <see cref="DiskEvery"/>, then after twice
    /// that and so on up to this, so one that can never work does not run more often than one that does.
    /// </summary>
    internal TimeSpan DiskGoodFor { get; init; } = DiskEvery;

    /// <summary>The read may be slow (a PowerShell on a loaded machine): it is made after the poll is out, and shown by the next one.</summary>
    internal bool DiskAfterPoll { get; init; }

    private readonly ITmanTransport _transport;
    private readonly TimeProvider _time;
    private readonly TimeSpan _interval;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _gate = new();
    private MachinePoll _last = MachinePoll.Never;
    /// <summary>A machine's clock is called wrong past this: an answer that took ten seconds to arrive is not a wrong clock.</summary>
    internal static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(30);

    // Polls overlap (the loop, a retry, the spawn gate, a handover's explicit poll): each is numbered when it starts,
    // and one that finishes after a later-started one has landed is not taken as the machine's state.
    private long _pollSeq;
    private long _lastSeq;
    // One capability probe at a time: a poll that finds one running waits for its answers rather than reading the
    // flags' defaults (all false) as the machine's capabilities.
    private readonly SemaphoreSlim _capsGate = new(1, 1);
    private DateTimeOffset _capsAt = DateTimeOffset.MinValue;
    private DateTimeOffset _diskAt = DateTimeOffset.MinValue;
    private FleetDiskReading? _disk;
    private int _diskFails;   // in a row

    /// <summary>Test seam: the next poll asks tman what it supports again.</summary>
    internal void ResetCapsForTests() => _capsAt = DateTimeOffset.MinValue;
    private bool _holdJson, _holdWait, _holdRunning, _holdTransfer, _watch, _runService, _runSize;
    private Process? _watcher;
    private Task? _loop;

    internal static readonly TimeSpan IdleInterval = TimeSpan.FromMinutes(2);

    /// <summary>The longest a machine whose reads keep failing is left (the idle wait before the attention-led pace).</summary>
    internal static readonly TimeSpan FailingMaxWait = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The least a machine over ssh is left after <paramref name="failures"/> polls in a row that got no report (unreachable,
    /// timed out, no tman): 30 s, doubling to <see cref="FailingMaxWait"/>. Each failing read is an ssh start, often one that
    /// waits out its connect timeout, so it is not repeated at the pace of a machine that answers. A Wake still asks at once.
    /// </summary>
    internal static TimeSpan FailingWait(int failures) => failures <= 0 ? TimeSpan.Zero
        : TimeSpan.FromTicks(Math.Min(FailingMaxWait.Ticks, TimeSpan.FromSeconds(30).Ticks << Math.Min(failures - 1, 8)));

    /// <summary>The longest such a machine is left while someone has the fleet open: they must see it come back.</summary>
    internal static readonly TimeSpan FailingWatchedWait = TimeSpan.FromMinutes(1);

    private int _failures;

    /// <summary>Whether someone has the fleet open now (<see cref="FailingWatchedWait"/>); null where nobody can.</summary>
    public Func<bool>? Watched { get; set; }

    /// <summary>How long to leave the machine alone after this poll (<see cref="FleetAllocations.RemoteWait"/>); null for its own interval.</summary>
    public Func<TimeSpan>? WaitNow { get; set; }

    /// <summary>The mode of its host this machine runs in, and what reads the mode the host is in; null for one that is always there.</summary>
    public string? WakesIn { get; init; }
    public string? HostName { get; init; }
    public Func<CancellationToken, Task<string?>>? HostMode { get; init; }

    /// <summary>This machine's reads over a connection a window holds to it; null where none can.</summary>
    public FleetHostReader? Held { get; set; }

    // The wait the loop went by last, and the last one that followed a report. A report is kept as stale by the second, never
    // the first: the back-off of a machine that is down would keep the runs it had on show for a quarter of an hour.
    private long _waitTicks;
    private long _reportedWaitTicks;
    internal TimeSpan WaitChosen => TimeSpan.FromTicks(Interlocked.Read(ref _waitTicks));

    /// <summary>Raised after every poll that changed what this machine reports.</summary>
    public Action? Changed { get; set; }

    /// <summary>Raised after EVERY poll, changed or not (the usage history samples each one).</summary>
    public Action<MachinePoll>? Polled { get; set; }

    /// <summary>Test seam: how a tman command runs.</summary>
    internal Func<ITmanTransport, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<TmanResult>> Run { get; set; } = TmanExec.RunAsync;

    /// <summary>Test seam: how a tman command that reads its stdin runs.</summary>
    internal Func<ITmanTransport, IReadOnlyList<string>, string?, TimeSpan, CancellationToken, Task<TmanResult>> RunWithInput { get; set; } = TmanExec.RunWithInputAsync;

    /// <summary>How the machine's free disk is read (<see cref="FleetDisk.ReaderFor"/>); null where it cannot be, and the disk is unknown.</summary>
    internal Func<CancellationToken, Task<FleetDiskReading?>>? ReadDisk { get; set; }

    /// <summary>Whether this machine's processes can be read (<see cref="ChainsAsync"/>): false for a Windows surface.</summary>
    public bool ReadsChains { get; init; } = true;

    /// <summary>How long one read of the machine's process chains may take: the connect, then the probe.</summary>
    internal static readonly TimeSpan ChainReadTimeout = TimeSpan.FromSeconds(TmanExec.ConnectTimeoutSeconds + 10);

    /// <summary>Test seam: runs the process probe (program, arguments, stdin) and returns its stdout, or null. Unset, it runs over the transport.</summary>
    internal Func<string, IReadOnlyList<string>, string, CancellationToken, Task<string?>>? RunShell { get; set; }

    // The process chains of the runs listed at the last poll, by start pid (a run's process, its runner's), on a machine reached
    // over ssh, where each read is an ssh start. Read in one go by the poll that first lists them, kept while they are listed:
    // what a run's ancestors and provenance variables were does not change while it runs, and a pid that is no longer listed is
    // dropped before it can be reused. A pid is known by the runs that list it (_runPids): a pid listed again by none of the
    // runs that listed it before is another process — a run that ended between two polls and a new one that got its pid — and
    // its chain is read again, never inherited.
    private readonly object _chainGate = new();
    private readonly Dictionary<int, IReadOnlyList<ProcStep>> _chains = [];
    private Dictionary<int, HashSet<string>> _runPids = [];
    private long _runPidsSeq;

    public string Machine => _transport.Machine;
    public ITmanTransport Transport => _transport;

    public FleetMachinePoller(ITmanTransport transport, TimeSpan interval, TimeProvider? time = null)
    {
        _transport = transport;
        _interval = interval;
        _time = time ?? TimeProvider.System;
    }

    public MachinePoll Last
    {
        get { lock (_gate) return _last; }
    }

    public void Start() => _loop ??= Task.Run(LoopAsync);

    /// <summary>Asks for a poll now (an admission, a cancel, a watch line).</summary>
    public void Wake()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    private async Task LoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            var reported = false;
            try { reported = (await PollOnceAsync(ct).ConfigureAwait(false)).State == "ok"; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { ServerLog.Log($"fleet: poll of {Machine} failed: {ex.GetType().Name}"); }
            if (!_transport.ViaSsh && _watch) EnsureWatcher();
            var wait = WaitAfter(reported);
            try
            {
                // A watch line arriving sooner than the plain interval after the last poll is held to the end of it
                // (WatchLine), and polled for then: what it announced is still read, at most an interval late.
                var spacing = WatchSpacingLeft();
                if (spacing > TimeSpan.Zero && spacing < wait)
                {
                    if (await WokenWithinAsync(spacing, ct).ConfigureAwait(false) || Volatile.Read(ref _watchPending) == 1) continue;
                    wait -= spacing;
                }
                await WokenWithinAsync(wait, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>How long the loop leaves the machine alone after a poll that did or did not get a report.</summary>
    internal TimeSpan WaitAfter(bool reported)
    {
        _failures = reported ? 0 : _failures + 1;
        var wait = !_transport.ViaSsh && _watcher is not null ? _interval * 6 : _interval;
        // Another machine: as often as someone looks, or its work needs (a Wake still asks at once).
        if (WaitNow is { } now) wait = now();
        if (reported) Interlocked.Exchange(ref _reportedWaitTicks, wait.Ticks);
        // Reads that keep failing over ssh back off, whoever looks, but to a minute at most while the fleet is open.
        var failing = _transport.ViaSsh ? FailingWait(_failures) : TimeSpan.Zero;
        if (failing > FailingWatchedWait && Watched?.Invoke() == true) failing = FailingWatchedWait;
        if (failing > wait) wait = failing;
        // While the machine is only stale it is asked again soon, however long the wait would be and however often it was woken:
        // it takes another failure to tell a machine that is gone from an answer that was lost.
        if (_transport.ViaSsh && (Last.State == "stale" || _failures == 1)) wait = FailingWait(1);
        Interlocked.Exchange(ref _waitTicks, wait.Ticks);
        return wait;
    }

    /// <summary>Waits for a wake, at most <paramref name="wait"/> on the poller's own clock. False when none came.</summary>
    private async Task<bool> WokenWithinAsync(TimeSpan wait, CancellationToken ct)
    {
        using var over = new CancellationTokenSource(wait, _time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(over.Token, ct);
        try { await _wake.WaitAsync(either.Token).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }

    /// <summary>One poll: the capability probe when due, then the queue and the runs.</summary>
    internal async Task<MachinePoll> PollOnceAsync(CancellationToken ct)
    {
        var seq = Interlocked.Increment(ref _pollSeq);
        var now = _time.GetUtcNow();
        // Whatever a watch line announced before this poll started, this poll reads.
        Interlocked.Exchange(ref _lastPollStartTicks, now.UtcTicks);
        Volatile.Write(ref _watchPending, 0);
        // One that was not answering is first looked up: off with its host in the other mode, it is not dialled.
        var modeRead = Last.State != "ok";   // once a poll, whatever an overlapping one makes of the machine meanwhile
        if (modeRead && await AsleepAsync(now, ct).ConfigureAwait(false) is { } off) return await LandAsync(seq, off, default, now, ct).ConfigureAwait(false);
        var queue = await ReadAsync(["queue", "--json"], ct).ConfigureAwait(false);
        var verdict = queue.Verdict(_transport.ViaSsh);
        // A poll that got a report is one; what one that got none makes of the machine is decided against its last state, under the gate.
        MachinePoll? got = null;
        (string State, string? Error, bool Answers) none = default;
        if (verdict != "ok" || queue.ExitCode != 0)
        {
            var state = verdict == "ok" ? "unreachable" : verdict;
            var error = verdict switch
            {
                "no-tman" => "tman is not installed there",
                _ when queue.TimedOut => "did not answer in time",
                _ when queue.StartFailed => "could not be reached",
                _ => ErrorText(queue.Stderr) ?? $"exit {queue.ExitCode}",
            };
            if (state == "no-tman") got = new MachinePoll(state, error, now, null, null, TmanCaps.NoTman);
            else if (!modeRead && await AsleepAsync(now, ct).ConfigureAwait(false) is { } gone) got = gone;
            else none = (state, error, queue.IsFromTheMachine(_transport.ViaSsh));
        }
        else
        {
            var report = queue.TooLarge ? null : TmanJson.ParseQueue(queue.Stdout);
            if (report is null)
            {
                // Cut off or garbled (an ssh line dropped mid-answer): as good as no answer, and treated as one.
                none = ("unreachable", queue.TooLarge ? "its queue report is too large to read" : "tman answered something that is not its queue report", true);
            }
            else
            {
                var ahead = ClockAheadBy(report.Now);
                await _capsGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (now - _capsAt > CapsEvery)
                    {
                        var hold = await HelpAsync("hold", ct).ConfigureAwait(false);
                        _holdJson = hold.Contains("--json", StringComparison.Ordinal);
                        _holdWait = _holdJson && hold.Contains("--wait", StringComparison.Ordinal);
                        _holdRunning = hold.Contains("--running", StringComparison.Ordinal);
                        // tman hold transfer: an admitted --wait hold moves to another owner pid without leaving the queue.
                        _holdTransfer = _holdWait && hold.Contains("tman hold transfer", StringComparison.Ordinal);
                        _watch = !_transport.ViaSsh && (await HelpAsync("watch", ct).ConfigureAwait(false)).Contains("watch", StringComparison.Ordinal);
                        // tman run --service (booked like a hold) and --cores/--mem (the booking's floor): how a server is booked small.
                        var run = await HelpAsync("run", ct).ConfigureAwait(false);
                        _runService = run.Contains("--service", StringComparison.Ordinal);
                        _runSize = run.Contains("--cores", StringComparison.Ordinal);
                        // Only once every answer is in: a poll that sees the probe done reads its answers.
                        _capsAt = now;
                    }
                }
                finally { _capsGate.Release(); }
                var ls = await ReadAsync(["ls", "--json"], ct).ConfigureAwait(false);
                var runs = ls.ExitCode == 0 && !ls.TooLarge ? TmanJson.ParseLs(ls.Stdout) : null;
                var unread = runs is not null ? null : "its run list could not be read: " + (ls.TimedOut ? "did not answer in time" : ls.StartFailed ? "could not be reached"
                    : ls.TooLarge ? "it is too large" : ls.ExitCode != 0 ? ErrorText(ls.Stderr) ?? $"exit {ls.ExitCode}" : "tman answered something that is not one");
                report = report with { Now = null };   // read; it moves on every poll, and says nothing of what the machine runs
                if (ahead != TimeSpan.Zero)
                {
                    report = report.Shifted(-ahead);
                    runs = runs?.Select(r => r.Shifted(-ahead)).ToList();
                }
                var disk = DiskAfterPoll ? _disk : await DiskAsync(now, ct).ConfigureAwait(false);
                got = new MachinePoll("ok", unread, now, report, runs, TmanCaps.From(report, _holdJson, _watch, _holdWait, _holdRunning, _holdTransfer, _runService, _runSize), disk, ClockAhead: ahead);
            }
        }
        return await LandAsync(seq, got, none, now, ct).ConfigureAwait(false);
    }

    /// <summary>Takes a poll's outcome as the machine's state, unless one that started later already is: a report (or a state of its own), else what no report makes of it.</summary>
    private async Task<MachinePoll> LandAsync(long seq, MachinePoll? got, (string State, string? Error, bool Answers) none, DateTimeOffset now, CancellationToken ct)
    {
        bool changed;
        MachinePoll next;
        lock (_gate)
        {
            next = got ?? NoReport(none.State, none.Error, none.Answers, now);
            // A poll that started before the one already applied says less than it: dropped.
            if (seq < _lastSeq) return next;
            _lastSeq = seq;
            changed = !SameContent(_last, next);
            _last = next;
        }
        // The runs this poll lists are noted before it is published, so a chain read for one of them from a consumer is kept; the
        // chains not known yet are read AFTER it is published, so the over-use check, a waiter's notice and the panel do not wait
        // up to ChainReadTimeout for an ssh they do not need.
        // Only a poll that got a report lists anything: a stale machine's old runs are not looked up on a machine that does not answer.
        var unread = next is { State: "ok", Runs: { } listed } ? NoteListedRuns(listed, seq) : [];
        Polled?.Invoke(next);
        if (changed) Changed?.Invoke();
        if (unread.Count > 0) await ReadNewChainsAsync(unread, ct).ConfigureAwait(false);
        if (DiskAfterPoll && next.State == "ok") await DiskAsync(now, ct).ConfigureAwait(false);
        return next;
    }

    /// <summary>The machine as off because its host is in its other mode; null when it is not that, or nobody could say.</summary>
    private async Task<MachinePoll?> AsleepAsync(DateTimeOffset now, CancellationToken ct) =>
        HostMode is { } read && await read(ct).ConfigureAwait(false) is { } mode && mode != WakesIn
            ? new MachinePoll("asleep", $"{HostName} is in {mode} mode; it runs in {WakesIn} mode", now, null, null, TmanCaps.Unknown with { State = "unreachable" })
            : null;

    /// <summary>
    /// A poll that brought no report. The first one in a row keeps the machine's last report, marked <c>stale</c>: one lost or
    /// garbled answer must not blank what it runs. A second one keeps it only within two plain intervals of the report; past
    /// that the machine is what the poll says, however long the wait between the two was. Under the gate. Model:
    /// tests/Statewalk/models/checked/fleet-machine-contact.kdl.
    /// </summary>
    private MachinePoll NoReport(string state, string? error, bool answers, DateTimeOffset now)
    {
        var prev = _last;
        var since = prev.DownSince ?? now;
        var answered = prev.State is "ok" or "no-tman" ? prev.PolledAt : prev.AnsweredAt;
        var keep = prev.State == "ok" ? Math.Max(_interval.Ticks, Interlocked.Read(ref _reportedWaitTicks)) * 3 : _interval.Ticks * 2;
        return state == "unreachable" && prev.State is "ok" or "stale" && prev.PolledAt is { } at && now - at < TimeSpan.FromTicks(keep)
            ? prev with { State = "stale", Error = error, Answers = answers, DownSince = since, AnsweredAt = answered }
            : new MachinePoll(state, error, now, null, null, prev.Caps with { State = state }, DownSince: since, AnsweredAt: answered, Answers: answers);
    }

    /// <summary>
    /// How far the machine's clock is ahead of ours, by the time in its report. Kept until it moves by more than the tolerance:
    /// how long an answer took differs from poll to poll, and a correction that followed it would move every time on every poll.
    /// </summary>
    private TimeSpan ClockAheadBy(DateTimeOffset? theirs)
    {
        if (theirs is not { } t) return TimeSpan.Zero;
        var by = t - _time.GetUtcNow();
        var held = Last.ClockAhead;
        if (by.Duration() <= ClockTolerance) return TimeSpan.Zero;
        return held != TimeSpan.Zero && (by - held).Duration() <= ClockTolerance ? held : by;
    }

    /// <summary>
    /// The machine's free disk: read when due, else the last reading. A read that fails is unknown (null) until the
    /// next one — never the reading before it, which would claim a figure nobody has.
    /// </summary>
    private async Task<FleetDiskReading?> DiskAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (ReadDisk is not { } read) return null;
        var again = TimeSpan.FromTicks(Math.Min(DiskEvery.Ticks << Math.Clamp(_diskFails - 1, 0, 10), DiskGoodFor.Ticks));
        if (now - _diskAt <= (_disk is null ? again : DiskGoodFor)) return _disk;
        _diskAt = now;
        try { _disk = await read(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _disk = null; }
        _diskFails = _disk is null ? _diskFails + 1 : 0;
        return _disk;
    }

    /// <summary>
    /// The process chains of <paramref name="pids"/> on this machine, one per pid in order (empty for a process that is gone), for core's
    /// provenance and the over-use check (FleetProvenanceSource). A listed run's chains come from the poll that listed it; whatever is not
    /// known yet is read in ONE probe, over the connection a window holds when it answers, else over the machine's own transport. Null when
    /// the machine cannot be read.
    /// </summary>
    public async Task<IReadOnlyList<IReadOnlyList<ProcStep>>?> ChainsAsync(IReadOnlyList<int> pids, CancellationToken ct)
    {
        if (!ReadsChains) return null;
        var wanted = pids.Where(p => p > 0).ToList();
        Dictionary<int, IReadOnlyList<ProcStep>> known;
        lock (_chainGate) known = wanted.Where(_chains.ContainsKey).Distinct().ToDictionary(p => p, p => _chains[p]);
        var missing = wanted.Where(p => !known.ContainsKey(p)).Distinct().ToList();
        if (missing.Count > 0)
        {
            if (await ReadChainsAsync(missing, ct).ConfigureAwait(false) is not { } read) return null;
            foreach (var (pid, chain) in read) known[pid] = chain;
        }
        return wanted.Select(p => known.GetValueOrDefault(p) ?? []).ToList();
    }

    /// <summary>
    /// The poll's half, before it is published: records the pids of the runs it lists, forgets the chains of pids no longer listed
    /// or listed now by other runs than before (a reused pid), and returns the pids whose chains are not known.
    /// </summary>
    private List<int> NoteListedRuns(IReadOnlyList<TmanEntry> runs, long seq)
    {
        if (!ReadsChains || !_transport.ViaSsh) return [];
        var listed = new Dictionary<int, HashSet<string>>();
        void List(int? pid, string run)
        {
            if (pid is not { } p || p <= 0) return;
            if (!listed.TryGetValue(p, out var by)) listed[p] = by = new(StringComparer.Ordinal);
            by.Add(run);
        }
        foreach (var r in runs)
        {
            if (r.State == "exited") continue;
            List(r.Pid, r.Id);
            List(r.RunnerPid, r.Id);
        }
        lock (_chainGate)
        {
            // A poll that started later has noted its list already: this one's would bring back runs that have ended.
            if (seq < _runPidsSeq) return [];
            _runPidsSeq = seq;
            foreach (var pid in _chains.Keys.ToList())
                if (!listed.TryGetValue(pid, out var now) || !_runPids.TryGetValue(pid, out var before) || !now.Overlaps(before))
                    _chains.Remove(pid);
            _runPids = listed;
            return listed.Keys.Where(p => !_chains.ContainsKey(p)).Order().Take(FleetHostRead.MaxProcPids).ToList();
        }
    }

    /// <summary>The poll's other half, after it is published: the chains it found unknown, all of them in one probe.</summary>
    private async Task ReadNewChainsAsync(IReadOnlyList<int> unread, CancellationToken ct)
    {
        List<int> missing;
        // A consumer of the published poll may have read some meanwhile.
        lock (_chainGate) missing = unread.Where(p => _runPids.ContainsKey(p) && !_chains.ContainsKey(p)).ToList();
        if (missing.Count == 0) return;
        try { await ReadChainsAsync(missing, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Not this poll's report: a run whose chain could not be read now is read when it is asked for.
            ServerLog.Log($"fleet.poll: process read on {Machine} failed: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Keeps what was read of the listed runs' pids, on a machine where a read is an ssh start: only of a pid one of the runs that
    /// listed it when the read began (<paramref name="asked"/>) still lists. A read can outlast its run, and the pid be another's by then.
    /// </summary>
    private void Keep(IReadOnlyDictionary<int, IReadOnlyList<ProcStep>> read, IReadOnlyDictionary<int, HashSet<string>> asked)
    {
        if (!_transport.ViaSsh) return;
        lock (_chainGate)
            foreach (var (pid, chain) in read)
                if (_runPids.TryGetValue(pid, out var now) && asked.TryGetValue(pid, out var then) && now.Overlaps(then)) _chains[pid] = chain;
    }

    /// <summary>One probe of <paramref name="pids"/>: over the held connection when it answers, else by starting the shell there.</summary>
    private async Task<IReadOnlyDictionary<int, IReadOnlyList<ProcStep>>?> ReadChainsAsync(IReadOnlyList<int> pids, CancellationToken ct)
    {
        Dictionary<int, HashSet<string>> asked;
        lock (_chainGate) asked = pids.Where(_runPids.ContainsKey).ToDictionary(p => p, p => _runPids[p]);
        var output = Held is { } held ? await held.ProcAsync(pids, ct).ConfigureAwait(false) : null;
        if (output is null)
        {
            var words = new List<string> { "-s", "--" };
            words.AddRange(pids.Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (_transport.ShellFor(words) is not { } cmd) return null;
            output = await (RunShell is { } seam ? seam(cmd.File, cmd.Args, ProcChain.Script, ct)
                : TmanExec.RunScriptAsync(_transport, words, ProcChain.Script, ChainReadTimeout, ct)).ConfigureAwait(false);
            if (output is null) return null;
        }
        var byStart = ProcChain.ParseByStart(output);
        // A pid the probe printed nothing for (not all digits never reaches it) is a process that is gone.
        var read = pids.ToDictionary(p => p, p => byStart.GetValueOrDefault(p) ?? (IReadOnlyList<ProcStep>)[]);
        Keep(read, asked);
        return read;
    }

    /// <summary>One tman read: over a connection a window holds to the machine when it gives one, else by starting tman there.</summary>
    private async Task<TmanResult> ReadAsync(IReadOnlyList<string> args, CancellationToken ct) =>
        (Held is { } held ? await held.TmanAsync(args, ct).ConfigureAwait(false) : null)
        ?? await Run(_transport, args, CallTimeout, ct).ConfigureAwait(false);

    /// <summary>What <c>tman help &lt;command&gt;</c> says; nothing when this tman has no such command.</summary>
    private async Task<string> HelpAsync(string command, CancellationToken ct)
    {
        var r = await ReadAsync(["help", command], ct).ConfigureAwait(false);
        var text = r.Stdout + r.Stderr;
        return r.ExitCode == 0 && !text.Contains("unknown command", StringComparison.OrdinalIgnoreCase) ? text : "";
    }

    // When the last poll started, and whether a watch line has come in since (see WatchLine).
    private long _lastPollStartTicks = DateTimeOffset.MinValue.UtcTicks;
    private int _watchPending;

    /// <summary>
    /// A line from <c>tman watch</c>: the queue changed. It wakes a poll, but never sooner than the plain interval after
    /// the last one started. tman announces every change, its queues' CPU budgets included, which move with the host's
    /// load: on a busy runner that was a line every second or two, and each one ran <c>tman queue</c> and
    /// <c>tman ls</c> — on a host whose tman store sits on a Windows mount, 180 ms of CPU a poll, more than the daemon
    /// spent on everything else. A line inside the interval is held and polled for when it ends (the loop), so the
    /// change is still read, at most one interval late; an explicit <see cref="Wake"/> (an admission, a cancel) still
    /// polls at once.
    /// </summary>
    internal void WatchLine()
    {
        Volatile.Write(ref _watchPending, 1);
        if (WatchSpacingLeft() <= TimeSpan.Zero) Wake();
    }

    /// <summary>How long a watch line must still wait before it may wake a poll: zero once an interval has passed.</summary>
    internal TimeSpan WatchSpacingLeft()
    {
        var since = _time.GetUtcNow().UtcTicks - Interlocked.Read(ref _lastPollStartTicks);
        return since >= _interval.Ticks ? TimeSpan.Zero : TimeSpan.FromTicks(_interval.Ticks - since);
    }

    /// <summary>Test seam: whether a wake is waiting for the loop.</summary>
    internal bool WakePendingForTest => _wake.CurrentCount > 0;

    /// <summary>Test seam: whether a watch line is waiting to be polled for.</summary>
    internal bool WatchPendingForTest => Volatile.Read(ref _watchPending) == 1;

    /// <summary>Starts <c>tman watch --json</c> once; every line it prints asks for a poll (<see cref="WatchLine"/>).</summary>
    private void EnsureWatcher()
    {
        if (_watcher is { HasExited: false }) return;
        _watcher?.Dispose();
        _watcher = null;
        var (file, args) = _transport.CommandFor(["watch", "--json"]);
        if (!FleetToolGate.Allows(file, args)) { _watch = false; return; }
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(file)) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = BeagleTerm.Utilities.LaunchDirectory.ForChildren() }; // home, not the daemon's /
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            var p = Process.Start(psi);
            if (p is null) return;
            p.OutputDataReceived += (_, e) => { if (e.Data is { } d && TmanJson.WatchRev(d) is not null) WatchLine(); };
            p.ErrorDataReceived += (_, _) => { };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            _watcher = p;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            _watch = false;
        }
    }

    /// <summary>
    /// What a failed call said, for the machine's error: its LAST lines, not its first. ssh writes the
    /// cause last, after whatever its config printed on the way — a <c>Match exec</c> written for sh and
    /// run by cmd.exe prints "The system cannot find the path specified." before every connect, and the
    /// first line alone hid "No ED25519 host key is known for …" behind it on every Windows box.
    /// </summary>
    internal static string? ErrorText(string s)
    {
        var lines = s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return null;
        var text = string.Join(" · ", lines.TakeLast(MaxErrorLines));
        return text.Length > MaxErrorChars ? "…" + text[^MaxErrorChars..] : text;
    }

    private const int MaxErrorLines = 3;
    private const int MaxErrorChars = 300;

    /// <summary>Whether two polls report the same thing (the time of the poll aside).</summary>
    private static bool SameContent(MachinePoll a, MachinePoll b) =>
        a.State == b.State && a.Error == b.Error && a.ClockAhead == b.ClockAhead && a.Disk == b.Disk
        && System.Text.Json.JsonSerializer.Serialize(new { a.Queue, a.Runs }) == System.Text.Json.JsonSerializer.Serialize(new { b.Queue, b.Runs });

    public void Dispose()
    {
        _cts.Cancel();
        _transport.Shell?.Dispose();
        try { if (_watcher is { HasExited: false }) _watcher.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        _watcher?.Dispose();
    }
}
