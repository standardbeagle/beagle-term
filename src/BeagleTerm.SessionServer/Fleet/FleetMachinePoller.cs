using System.Diagnostics;
using System.ComponentModel;
using BeagleTerm.SessionServer.Provenance;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>What one machine looked like at its last poll.</summary>
internal sealed record MachinePoll(
    string State,                          // ok | stale | unreachable | no-tman | unknown
    string? Error,
    DateTimeOffset? PolledAt,
    TmanQueueReport? Queue,
    IReadOnlyList<TmanEntry>? Runs,
    TmanCaps Caps,
    // The free space of its home filesystem, read every FleetMachinePoller.DiskEvery; null when not known.
    FleetDiskReading? Disk = null)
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

    private readonly ITmanTransport _transport;
    private readonly TimeProvider _time;
    private readonly TimeSpan _interval;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _gate = new();
    private MachinePoll _last = MachinePoll.Never;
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

    private int _failures;

    /// <summary>How long to leave the machine alone after this poll (<see cref="FleetAllocations.RemoteWait"/>); null for its own interval.</summary>
    public Func<TimeSpan>? WaitNow { get; set; }

    /// <summary>This machine's reads over a connection a window holds to it; null where none can.</summary>
    public FleetHostReader? Held { get; set; }

    // The wait the loop went by last: a report is kept as stale for three of them.
    private long _waitTicks;
    internal TimeSpan WaitChosen => TimeSpan.FromTicks(Interlocked.Read(ref _waitTicks));

    /// <summary>Raised after every poll that changed what this machine reports.</summary>
    public Action? Changed { get; set; }

    /// <summary>Raised after EVERY poll, changed or not (the usage history samples each one).</summary>
    public Action<MachinePoll>? Polled { get; set; }

    /// <summary>Test seam: how a tman command runs.</summary>
    internal Func<ITmanTransport, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<TmanResult>> Run { get; set; } = TmanExec.RunAsync;

    /// <summary>How the machine's free disk is read (<see cref="FleetDisk.ReaderFor"/>); null where it cannot be, and the disk is unknown.</summary>
    internal Func<CancellationToken, Task<FleetDiskReading?>>? ReadDisk { get; set; }

    /// <summary>Whether this machine's processes can be read (<see cref="ChainsAsync"/>): false for a Windows surface.</summary>
    public bool ReadsChains { get; init; } = true;

    /// <summary>How long one read of the machine's process chains may take: the connect, then the probe.</summary>
    internal static readonly TimeSpan ChainReadTimeout = TimeSpan.FromSeconds(TmanExec.ConnectTimeoutSeconds + 10);

    /// <summary>Test seam: runs the process probe (program, arguments, stdin) and returns its stdout, or null.</summary>
    internal Func<string, IReadOnlyList<string>, string, CancellationToken, Task<string?>> RunShell { get; set; } =
        (file, args, stdin, ct) => ProcChain.RunShAsync(file, args, stdin, ChainReadTimeout, ct);

    // The process chains of the runs listed at the last poll, by start pid (a run's process, its runner's), on a machine reached
    // over ssh, where each read is an ssh start. Read in one go by the poll that first lists them, kept while they are listed:
    // what a run's ancestors and provenance variables were does not change while it runs, and a pid that is no longer listed is
    // dropped before it can be reused. A pid is known by the runs that list it (_runPids): a pid listed again by none of the
    // runs that listed it before is another process — a run that ended between two polls and a new one that got its pid — and
    // its chain is read again, never inherited.
    private readonly object _chainGate = new();
    private readonly Dictionary<int, IReadOnlyList<ProcStep>> _chains = [];
    private Dictionary<int, HashSet<string>> _runPids = [];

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
            _failures = reported ? 0 : _failures + 1;
            if (!_transport.ViaSsh && _watch) EnsureWatcher();
            var wait = !_transport.ViaSsh && _watcher is not null ? _interval * 6 : _interval;
            // Another machine: as often as someone looks, or its work needs (a Wake still asks at once).
            if (WaitNow is { } now) wait = now();
            // Reads that keep failing over ssh back off, whoever looks.
            if (_transport.ViaSsh && FailingWait(_failures) is var failing && failing > wait) wait = failing;
            Interlocked.Exchange(ref _waitTicks, wait.Ticks);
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
        var queue = await ReadAsync(["queue", "--json"], ct).ConfigureAwait(false);
        var verdict = queue.Verdict(_transport.ViaSsh);
        MachinePoll next;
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
            next = state == "no-tman" ? new MachinePoll(state, error, now, null, null, TmanCaps.NoTman) : NoReport(state, error, now);
        }
        else
        {
            var report = TmanJson.ParseQueue(queue.Stdout);
            if (report is null)
            {
                // Cut off or garbled (an ssh line dropped mid-answer): as good as no answer, and treated as one.
                next = NoReport("unreachable", "tman answered something that is not its queue report", now);
            }
            else
            {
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
                var runs = ls.ExitCode == 0 ? TmanJson.ParseLs(ls.Stdout) : null;
                var disk = await DiskAsync(now, ct).ConfigureAwait(false);
                next = new MachinePoll("ok", null, now, report, runs, TmanCaps.From(report, _holdJson, _watch, _holdWait, _holdRunning, _holdTransfer, _runService, _runSize), disk);
            }
        }
        bool changed;
        lock (_gate)
        {
            // A poll that started before the one already applied says less than it: dropped.
            if (seq < _lastSeq) return next;
            _lastSeq = seq;
            changed = !SameContent(_last, next);
            _last = next;
        }
        // The runs this poll lists are noted before it is published, so a chain read for one of them from a consumer is kept; the
        // chains not known yet are read AFTER it is published, so the over-use check, a waiter's notice and the panel do not wait
        // up to ChainReadTimeout for an ssh they do not need.
        var unread = next.Runs is { } listed ? NoteListedRuns(listed) : [];
        Polled?.Invoke(next);
        if (changed) Changed?.Invoke();
        if (unread.Count > 0) await ReadNewChainsAsync(unread, ct).ConfigureAwait(false);
        return next;
    }

    /// <summary>
    /// A poll that brought no report: a machine that answered recently keeps its last one, marked <c>stale</c>, for a
    /// while — one lost or garbled answer must not blank what it runs. After that it has none.
    /// </summary>
    private MachinePoll NoReport(string state, string? error, DateTimeOffset now)
    {
        var prev = Last;
        return state == "unreachable" && prev.State is "ok" or "stale" && prev.PolledAt is { } at
               && now - at < TimeSpan.FromTicks(Math.Max(_interval.Ticks, Interlocked.Read(ref _waitTicks))) * 3
            ? prev with { State = "stale", Error = error }
            : new MachinePoll(state, error, now, null, null, prev.Caps with { State = state });
    }

    /// <summary>
    /// The machine's free disk: read when due, else the last reading. A read that fails is unknown (null) until the
    /// next one — never the reading before it, which would claim a figure nobody has.
    /// </summary>
    private async Task<FleetDiskReading?> DiskAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (ReadDisk is not { } read) return null;
        if (now - _diskAt <= DiskEvery) return _disk;
        _diskAt = now;
        try { _disk = await read(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _disk = null; }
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
            Keep(read);
        }
        return wanted.Select(p => known.GetValueOrDefault(p) ?? []).ToList();
    }

    /// <summary>
    /// The poll's half, before it is published: records the pids of the runs it lists, forgets the chains of pids no longer listed
    /// or listed now by other runs than before (a reused pid), and returns the pids whose chains are not known.
    /// </summary>
    private List<int> NoteListedRuns(IReadOnlyList<TmanEntry> runs)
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
        try { if (await ReadChainsAsync(missing, ct).ConfigureAwait(false) is { } read) Keep(read); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Not this poll's report: a run whose chain could not be read now is read when it is asked for.
            ServerLog.Log($"fleet.poll: process read on {Machine} failed: {ex.GetType().Name}");
        }
    }

    /// <summary>Keeps the chains of the listed runs' pids, on a machine where a read is an ssh start.</summary>
    private void Keep(IReadOnlyDictionary<int, IReadOnlyList<ProcStep>> read)
    {
        if (!_transport.ViaSsh) return;
        lock (_chainGate)
            foreach (var (pid, chain) in read)
                if (_runPids.ContainsKey(pid)) _chains[pid] = chain;
    }

    /// <summary>One probe of <paramref name="pids"/>: over the held connection when it answers, else by starting the shell there.</summary>
    private async Task<IReadOnlyDictionary<int, IReadOnlyList<ProcStep>>?> ReadChainsAsync(IReadOnlyList<int> pids, CancellationToken ct)
    {
        var output = Held is { } held ? await held.ProcAsync(pids, ct).ConfigureAwait(false) : null;
        if (output is null)
        {
            var words = new List<string> { "-s", "--" };
            words.AddRange(pids.Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (_transport.ShellFor(words) is not { } cmd) return null;
            output = await RunShell(cmd.File, cmd.Args, ProcChain.Script, ct).ConfigureAwait(false);
            if (output is null) return null;
        }
        var byStart = ProcChain.ParseByStart(output);
        // A pid the probe printed nothing for (not all digits never reaches it) is a process that is gone.
        return pids.ToDictionary(p => p, p => byStart.GetValueOrDefault(p) ?? (IReadOnlyList<ProcStep>)[]);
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
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true,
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
        a.State == b.State && a.Error == b.Error && a.Disk == b.Disk
        && System.Text.Json.JsonSerializer.Serialize(new { a.Queue, a.Runs }) == System.Text.Json.JsonSerializer.Serialize(new { b.Queue, b.Runs });

    public void Dispose()
    {
        _cts.Cancel();
        try { if (_watcher is { HasExited: false }) _watcher.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        _watcher?.Dispose();
    }
}
