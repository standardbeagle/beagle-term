using System.Collections.Concurrent;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Addons;

/// <summary>A live process carrying an add-on's tag.</summary>
internal sealed record AddonProcess(string ProcessId, DateTime StartedAt);

/// <summary>The service booking an add-on asks for: its floor, which tman raises from what it measures.</summary>
/// <param name="Recycle">What tman recycles it by, where it does that.</param>
/// <param name="Restart">The rule tman restarts it by, where it does that (<see cref="IServiceRunner"/>); null: the supervisor does.</param>
internal sealed record AddonBooking(double Cores, int MemoryMb, string? Restart = null, RecycleRules? Recycle = null);

/// <summary>How an add-on's process ended: its exit code (null when not known) and the end of its output.</summary>
internal sealed record AddonExit(int? ExitCode, string? Tail);

/// <summary>A start the server would not make now (it is draining for a replace): tried again later, never counted as a crash.</summary>
/// <param name="underWay">The start was made and has not answered yet: it may still come to a copy.</param>
internal sealed class AddonStartDeferred(string message, bool underWay = false) : Exception(message)
{
    public bool UnderWay => underWay;
}

/// <summary>
/// What the supervisor needs of the daemon, and nothing more: the daemon's own implementation spawns through its own
/// <c>process.spawn</c> (<see cref="DaemonAddonHost"/>); the tests' is a fake with a clock.
/// </summary>
internal interface IAddonHost
{
    string MachineName { get; }
    string Home { get; }
    /// <summary>The live processes carrying <paramref name="tag"/>, oldest first.</summary>
    IReadOnlyList<AddonProcess> Tagged(string tag);
    /// <summary>Every live process carrying any add-on's tag, with it.</summary>
    IReadOnlyList<(string ProcessId, string Tag)> AllTagged();
    /// <summary>The program a command names on this host, or null when it is not there.</summary>
    string? Resolve(string command);
    /// <summary>
    /// Starts it, tagged; its process id. <paramref name="booking"/>: booked as a long-lived service where this host runs
    /// launched work under tman (the daemon's one booking decision, LaunchBooking), at that floor; null starts it as
    /// is. Throws <see cref="AddonStartDeferred"/> when the server starts nothing now.
    /// </summary>
    /// <param name="cwd">The folder it runs in; null: the user's home.</param>
    /// <param name="once">Asks after a start that is still under way and must not become two: its process is the answer, also when it has ended.</param>
    /// <param name="comesBack">No plan waits for it to end, so it is started also while the server drains for one.</param>
    Task<string> SpawnAsync(string name, string program, string[] args, string? cwd, string tag, AddonBooking? booking,
        IReadOnlyList<string> secrets, CancellationToken ct, bool once = false, bool comesBack = false);
    /// <summary>Which of these secrets this host does not hold now: an add-on is never started without a key it asked for.</summary>
    IReadOnlyList<string> MissingSecrets(IReadOnlyList<string> names);
    /// <summary>
    /// The add-on's mark on the status bar while it is not running as it should (tone <c>warn</c> or <c>bad</c>); a null
    /// <paramref name="text"/> takes it off.
    /// </summary>
    void Mark(string name, string? text, string? title, string? tone);
    /// <summary>An add-on appeared or changed in the file without anyone asking the daemon: said once.</summary>
    void AddedOutside(string name, string? commandLine);
    /// <summary>Completes when the process has ended.</summary>
    Task<AddonExit> WaitForExitAsync(string processId, CancellationToken ct);
    /// <summary>Ends the process and waits (bounded) until it has; false when it is still alive.</summary>
    Task<bool> StopAsync(string processId);
    /// <summary>The server is stopping or handing its terminals over: an add-on that ends now is not a crash.</summary>
    bool Stopping { get; }
    /// <summary>Raises (or, with a null title, withdraws) the add-on's one host notice.</summary>
    void Notice(string name, string? title, string body, bool amend = false);
    /// <summary>The notice that a service seems to leak memory, apart from <see cref="Notice"/>: it runs, and may fail for another reason meanwhile.</summary>
    void LeakNotice(string name, string? title, string body);
    /// <summary>The record an earlier server's stop left for a process of ours: taken, since nothing else restarts an add-on.</summary>
    void ForgetCut(string processId);
    /// <summary>What restarts services on this host, when something does.</summary>
    IServiceRunner? Runner => null;
    /// <summary>
    /// The command the terminal's own program reported to be continued with (OSC 7577). Null when it reported none, and when one of
    /// the programs it started did: that one is not the service.
    /// </summary>
    ResumeCommand? ResumeOf(string processId) => null;
    /// <summary>The server is about to stop: asks the process to leave, and ends it when it has not after <paramref name="grace"/>.</summary>
    Task LeaveAsync(string processId, TimeSpan grace);
    /// <summary>What the program in that terminal says of itself (OSC 7501); null when it says nothing.</summary>
    ProgramStatusRecord? WordOf(string processId) => null;
    /// <summary>The program in that terminal ended at this time and another copy runs there: nothing said up to then holds.</summary>
    void ForgetWords(string processId, DateTimeOffset until) { }
    /// <summary>Terminals marked as an outside service's whose tag is not one of these are ordinary ones again.</summary>
    void KeepOutside(IReadOnlySet<string> tags) { }
    /// <summary>Whether this process, just started, is a run of <see cref="Runner"/>.</summary>
    bool IsRun(string processId) => false;
}

/// <summary>An add-on as <c>addon.list</c>, Settings and <c>bctl addon list</c> show it.</summary>
internal sealed record AddonView(
    string Name, string Command, string Host, bool Enabled, bool Service, string State, string? ProcessId,
    DateTimeOffset? StartedAt, DateTimeOffset? RetryAt, string? LastError, DateTimeOffset? LastErrorAt, string? LastOutput,
    int RecentCrashes, AddonEntry? Entry = null, ProgramStatusRecord? Says = null, bool Restarted = false, RecycleView? Recycling = null)
{
    public object Wire() => new
    {
        name = Name, command = Command, host = Host, enabled = Enabled, service = Service, state = State,
        processId = ProcessId, startedAt = StartedAt, retryAt = RetryAt, lastError = LastError, lastErrorAt = LastErrorAt,
        lastOutput = LastOutput, recentCrashes = RecentCrashes, about = Entry?.About, addedBy = Entry?.AddedBy, secrets = Entry?.Secrets,
    };
}

/// <summary>The entry a change was decided on (<see cref="AddonEntry.Stamp"/>; null: there was none).</summary>
internal readonly record struct AddonExpectation(string? Stamp);

/// <summary>Why a request about an add-on was refused, in a word the wire carries.</summary>
internal sealed class AddonRefusal(string reason, string message) : Exception(message)
{
    public string Reason { get; } = reason;
}

/// <summary>
/// The daemon's add-ons (docs/features/addons.md): it starts every enabled add-on of its host when it starts, and after a
/// restart or a live upgrade, ONCE — a copy still running (a live upgrade's successor, a crash whose terminals the PTY
/// host kept) is taken back, never started beside. It restarts a crashed one with a growing wait, stops one that crashes
/// three times in ten minutes and says so with its last output, and says once that one cannot start because its command
/// is missing, trying again only when its entry changes.
///
/// <para>
/// <b>One owner, one lock.</b> Every decision — a pass over the file, an exit, the user's enable, restart or add — is made
/// under one gate, and every start goes through <see cref="StartOrAdoptAsync"/>, which looks for a live process carrying the
/// add-on's tag first. That is the protection the state model holds it to (tests/Statewalk/models/checked/addon-lifecycle.kdl):
/// without the look, a server that took over a running add-on starts a second one.
/// </para>
/// </summary>
internal sealed partial class AddonSupervisor : IDisposable
{
    /// <summary>How often the file is looked at for a change made by hand.</summary>
    internal static readonly TimeSpan ConfigPoll = TimeSpan.FromSeconds(5);

    /// <summary>The key of the one notice about the file itself: not a valid add-on name, so it never meets one's.</summary>
    internal const string FileNoticeName = "-file";

    private sealed class Runtime(AddonEntry entry, AddonRecord record)
    {
        public AddonEntry Entry = entry;
        public readonly AddonRecord Record = record;
        public string State = AddonStates.Pending;
        public string? ProcessId;
        public DateTimeOffset? StartedAt;
        public DateTimeOffset? RetryAt;
        public List<DateTimeOffset> Crashes = [];
        public int Consecutive;
        public bool Adopted;
        /// <summary>The terminal an outside supervisor runs it in. Never <see cref="ProcessId"/>, which is a copy of our own.</summary>
        /// <summary>When the notice of its error goes, once it says something else.</summary>
        public DateTimeOffset? ErrorOverAt { get; set; }
        public string? OutsideProcessId;
        /// <summary>A start was made that has not answered: the next pass asks after it.</summary>
        public bool StartUnderWay;
        /// <summary>Its terminal ended under a runner, whose word on it is not in yet.</summary>
        public AddonExit? EndedUnseen;
        /// <summary>The crashes a runner counts; null: the supervisor's own (<see cref="Crashes"/>).</summary>
        public int? RunCrashes;
        /// <summary>What tman last said of its run, for what is shown of its recycling.</summary>
        public SupervisedRun? LastRun;
        /// <summary>The copy that runs was started because the one before it had ended by itself.</summary>
        public bool Restarted;
        public string? ShownProcessId => Entry.Outside ? OutsideProcessId : ProcessId;
    }

    private readonly IAddonHost _host;
    private readonly SupervisedKind _kind;
    private readonly string _configPath;
    private readonly AddonStateFile _stateFile;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, Runtime> _addons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AddonRecord> _records;
    private readonly ConcurrentQueue<(string ProcessId, AddonExit Exit)> _exits = new();
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly CancellationTokenSource _cts = new();
    private (long, DateTime)? _stamp;
    /// <summary>A hand edit that would end a running add-on, seen once: taken when the file still reads the same next pass.</summary>
    private (long, DateTime)? _settling;
    private bool _hasSettling;
    /// <summary>
    /// Processes the supervisor asked to end, and when it last asked: never taken back as the add-on while they are dying,
    /// asked again every <see cref="AddonRules.StopRetry"/>, and forgotten when they have gone.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _ending = new();
    /// <summary>The add-ons (<see cref="SupervisedKind.Tag"/>) the file declared when it was last read; null until it has been.</summary>
    private HashSet<string>? _declared;
    private bool _readOnce;
    private bool _forgotCuts;
    private bool _readSwitches;
    private IReadOnlyList<string> _problems = [];
    private IReadOnlyList<string> _off = [];
    private Task? _loop;
    private bool _tookEntries;

    public AddonSupervisor(IAddonHost host, string configPath, AddonStateFile stateFile, TimeProvider? time = null,
        SupervisedKind? kind = null)
    {
        _kind = kind ?? SupervisedKind.Addon;
        _host = host;
        _configPath = configPath;
        _stateFile = stateFile;
        _time = time ?? TimeProvider.System;
        _records = stateFile.Load();
    }

    public string ConfigPath => _configPath;

    /// <summary>The other hooked-up things switched off on this host changed (or were read for the first time).</summary>
    internal Action<IReadOnlySet<string>>? SwitchesChanged { get; set; }

    /// <summary>Exits seen and not yet decided on (tests wait for one before their next pass).</summary>
    internal int PendingExitsForTests => _exits.Count;

    /// <summary>The exit of this one process was seen and not yet decided on; the count says nothing of whose it is.</summary>
    internal bool IsExitPendingForTests(string processId) => _exits.Any(e => e.ProcessId == processId);

    /// <summary>Starts the loop: a pass now, then on every exit, request and file change, and when a wait is due.</summary>
    public void Start() => _loop ??= Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { await ReconcileAsync(_cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
            catch (Exception ex) { ServerLog.Log($"{_kind.Log}: pass failed: {ex.GetType().Name}: {ex.Message}"); }

            var wait = ConfigPoll;
            var now = _time.GetUtcNow();
            lock (_addons)
                foreach (var rt in _addons.Values)
                    if (rt.RetryAt is { } at && at - now < wait) wait = at - now;
            if (wait < TimeSpan.FromMilliseconds(50)) wait = TimeSpan.FromMilliseconds(50);
            try { await _wake.WaitAsync(wait, _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Stops deciding: nothing is started or restarted after this. What runs is left to the server's own end.</summary>
    public void Stop()
    {
        if (!_cts.IsCancellationRequested) _cts.Cancel();
    }

    public void Dispose()
    {
        Stop();
        _cts.Dispose();
    }

    /// <summary>One pass: exits seen, the file re-read when it changed, and every add-on brought to what its entry says.</summary>
    public async Task ReconcileAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { await ReconcileLockedAsync(force: false, ct).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task ReconcileLockedAsync(bool force, CancellationToken ct)
    {
        if (_cts.IsCancellationRequested) return;
        _pass++;
        while (_exits.TryDequeue(out var exited)) OnExit(exited.ProcessId, exited.Exit);

        var stamp = AddonConfigFile.Stamp(_configPath);
        if (force || !_readOnce || stamp != _stamp)
        {
            var config = AddonConfigFile.Read(_configPath, _kind);
            // A hand edit that would end a running add-on is taken only once the file reads the same on the next pass: an
            // editor that truncates the file and then writes it is caught between the two, and that is not a removal.
            if (!force && _readOnce && EndsARunningAddon(config) && !(_hasSettling && _settling == stamp))
            {
                _settling = stamp;
                _hasSettling = true;
                ServerLog.Log($"{_kind.Log}: {Path.GetFileName(_configPath)} changed and would end a running add-on; taken if it reads the same next pass");
            }
            else
            {
                _stamp = stamp;
                _hasSettling = false;
                _readOnce = true;
                Apply(config);
            }
        }

        if (!_forgotCuts)
        {
            _forgotCuts = true;
            foreach (var record in _records.Values)
                if (record.ProcessId is { } pid) _host.ForgetCut(pid);
        }

        if (force || !_exits.IsEmpty) ForgetRuns();
        await EndUndeclaredRunsAsync().ConfigureAwait(false);
        var alive = _host.AllTagged();
        foreach (var pid in _ending.Keys)
            if (!alive.Any(p => p.ProcessId == pid)) _ending.TryRemove(pid, out _);
        // A copy whose add-on the file no longer names (removed now, or while no server was there to end it) is ended.
        if (_declared is { } declared && !_host.Stopping)
            foreach (var (pid, tag) in alive)
                if (!declared.Contains(tag)) _ = EndAsync(pid);

        List<Runtime> all;
        lock (_addons) all = _addons.Values.ToList();
        foreach (var rt in all)
        {
            if (_cts.IsCancellationRequested || _host.Stopping || _leaving) break;
            await StepAsync(rt, ct).ConfigureAwait(false);
            NoteResume(rt);
            SayItsError(rt);
        }
        Save();
    }

    /// <summary>Takes the file's entries in: new ones start pending, a changed one starts over, a removed one is stopped.</summary>
    private void Apply(AddonConfig config)
    {
        foreach (var p in config.Problems) ServerLog.Log($"{_kind.Log}: {p}");
        if (!config.Usable)
        {
            // The file cannot be used at all (a syntax error, too large, unreadable): it says nothing about which add-ons
            // should run, so what runs keeps running as last read — a typo saved by hand must never end every add-on.
            _problems = [.. config.Problems, $"The {_kind.Name}s are kept as they were until the file reads again."];
            ServerLog.Log($"{_kind.Log}: {Path.GetFileName(_configPath)} cannot be used; what runs is kept as last read");
            _host.Notice(FileNoticeName, $"{Path.GetFileName(_configPath)} has a problem",
                $"{config.Problems[0]}\n\nThe {_kind.Name}s keep running as they were last read; nothing is started, stopped or "
                + $"changed until the file reads again. Fix it in `{_configPath}`.");
            return;
        }
        _problems = config.Problems;
        _host.Notice(FileNoticeName, null, "");
        if (!_readSwitches || !_off.SequenceEqual(config.Off ?? []))
        {
            _readSwitches = true;
            _off = config.Off ?? [];
            SwitchesChanged?.Invoke(_off.ToHashSet(StringComparer.Ordinal));
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recordsLost = _stateFile.Unread && !_tookEntries;
        _tookEntries = true;
        foreach (var entry in config.Entries)
        {
            seen.Add(entry.Name);
            // Back under its name: a new one, except that a run of the old one may still live.
            if (_records.TryGetValue(entry.Name, out var old) && old.Removed) _records[entry.Name] = old.ForNewEntry();
            SayIfAddedOutside(entry);
            Runtime? rt;
            lock (_addons) _addons.TryGetValue(entry.Name, out rt);
            if (rt is null)
            {
                var record = _records.TryGetValue(entry.Name, out var r) ? r : new AddonRecord();
                _records[entry.Name] = record;
                // Its entry was changed while no server ran: it is tried afresh, as when that happens under one (StartOver).
                if (record.NotifiedFingerprint != entry.Fingerprint) TakeBackNotice(entry.Name, record);
                // Nobody can say whether it had its one run: the user starts it.
                if (recordsLost && entry.Restart == RestartRules.Never) record.RanFingerprint = entry.Fingerprint;
                // Nor whether tman was given a run of it that still lives.
                if (recordsLost && _host.Runner is { Missing: false } tman && GoesUnder(tman, entry)) (record.RunsSince, record.RunsGuessed) = (_time.GetUtcNow(), true);
                rt = new Runtime(entry, record);
                // A stop the last server made for this very configuration stands: it waits for a change, as before.
                if (record.StoppedFingerprint == entry.Fingerprint && AddonStates.WaitsForUser(record.State))
                    rt.State = record.State!;
                lock (_addons) _addons[entry.Name] = rt;
                continue;
            }
            if (rt.Entry.Fingerprint != entry.Fingerprint)
            {
                ServerLog.Log($"{_kind.Log}: {entry.Name}: its entry changed");
                // From an outside supervisor to this one: what was shown was that one's terminal, and none of ours runs.
                if (AddonStates.WaitsForUser(rt.State) || (rt.Entry.Outside && !entry.Outside)) StartOver(rt);
                // The copy that runs, or is being started, is the one run of the changed entry too.
                else if (entry.Restart == RestartRules.Never && (rt.ProcessId is not null || rt.Record.RunsSince is not null || rt.StartUnderWay))
                    rt.Record.RanFingerprint = entry.Fingerprint;
                rt.Entry = entry;
                // A running copy keeps running what it was started as until the entry is restarted (Settings, bctl addon restart).
            }
            else rt.Entry = entry;
        }

        if (_kind.HasRules)
            _host.KeepOutside(config.Entries.Where(e => e.Outside).Select(e => e.Name).Concat(config.Held ?? new HashSet<string>())
                .Select(SupervisedKind.OutsideTag).ToHashSet(StringComparer.Ordinal));
        _declared = config.Entries.Select(e => e.Name).Concat(config.Held ?? new HashSet<string>()).Select(_kind.Tag).ToHashSet(StringComparer.Ordinal);
        List<Runtime> removed;
        // An add-on whose entry has a problem is held as it was (Held): only one the file no longer names is removed.
        lock (_addons) removed = _addons.Values.Where(rt => !seen.Contains(rt.Entry.Name) && !config.Declares(rt.Entry.Name)).ToList();
        foreach (var rt in removed)
        {
            ServerLog.Log($"{_kind.Log}: {rt.Entry.Name}: removed from {Path.GetFileName(_configPath)}");
            lock (_addons) _addons.Remove(rt.Entry.Name);
            if (RunnerOf(rt.Record, rt.Entry) is null) _records.Remove(rt.Entry.Name);
            else rt.Record.Removed = true;
            TakeBackLeak(rt.Entry.Name, rt.Record);
            _host.Notice(rt.Entry.Name, null, "");
            _host.Mark(rt.Entry.Name, null, null, null);
        }
        // One removed while no server ran: only its record is left to say that a notice stands.
        foreach (var (name, record) in _records)
        {
            if (seen.Contains(name) || config.Declares(name)) continue;
            // The file may have been read while an editor was writing it: that it had its one run is kept (AddAsync forgets it).
            var ran = record.RanFingerprint;
            TakeBackNotice(name, record);
            TakeBackLeak(name, record);
            record.RanFingerprint = ran;
        }
    }

    /// <summary>The user was told that this add-on does not work, and that no longer holds: it is off, removed, another machine's, or its entry is another now.</summary>
    private void TakeBackNotice(string name, AddonRecord record)
    {
        if (record.SaidError is not null)
        {
            record.SaidError = null;
            if (record.NotifiedState is null) _host.Notice(name, null, "");
        }
        if (record.NotifiedState is null) return;
        // Wanted again, it is tried again, and the same trouble is said again.
        record.NotifiedState = null;
        record.StoppedFingerprint = null;
        record.RanFingerprint = null;
        _host.Notice(name, null, "");
    }

    /// <summary>
    /// The file is the user's to edit, and it is also any program's of theirs: what appears in it without the daemon being
    /// asked (<see cref="AddAsync"/>, where the user is) is said once, naming what now starts with the server. One that something
    /// else starts is not said: nothing runs by it here, unless something did until now.
    /// </summary>
    private void SayIfAddedOutside(AddonEntry entry)
    {
        var known = _records.GetValueOrDefault(entry.Name);
        if (known is null) _records[entry.Name] = known = new AddonRecord();
        else if (known.KnownFingerprint is null && known.State is not null)
        {
            known.Know(entry, _host.MachineName); // declared before the daemon kept this: nothing new
            return;
        }
        var ranHere = known.KnownRunsHere;
        var same = known.KnownFingerprint == entry.Stamp;
        known.Know(entry, _host.MachineName);
        if (same || entry.Outside && !ranHere) return;
        // The health command of its recycling is run too.
        _host.AddedOutside(entry.Name, entry.Outside ? null : entry.CommandLine + (entry.Recycle?.Health is { } health ? " (health command: " + AddonRules.ShownLine(health) + ")" : ""));
    }

    /// <summary>Whether applying <paramref name="config"/> would end an add-on that is running now.</summary>
    private bool EndsARunningAddon(AddonConfig config)
    {
        if (!config.Usable) return false;
        lock (_addons)
            return _addons.Values.Any(rt => (rt.ProcessId is not null || rt.Record.RunsSince is not null) && !config.Declares(rt.Entry.Name));
    }

    /// <summary>Back to pending with a clean slate: the user's act (enable, restart, a changed entry) after a stop.</summary>
    private void StartOver(Runtime rt)
    {
        rt.State = AddonStates.Pending;
        rt.Crashes.Clear();
        rt.Consecutive = 0;
        rt.RetryAt = null;
        rt.StartUnderWay = false;
        rt.OutsideProcessId = null;
        rt.EndedUnseen = null;
        rt.RunCrashes = null;
        rt.Restarted = false;
        if (rt.Record.RunsSince is not null) rt.Record.RunsSince = _time.GetUtcNow(); // one may live still; how an older one ended is past
        rt.Record.StoppedFingerprint = null;
        rt.Record.RanFingerprint = null;
        // The notice goes with this, so the same trouble after it is said again.
        rt.Record.NotifiedState = null;
        rt.Record.SaidError = null;
        _host.Notice(rt.Entry.Name, null, "");
        rt.LastRun = null; // the notice of a leak stands with tman's run, which this may leave alone
    }

    private async Task StepAsync(Runtime rt, CancellationToken ct)
    {
        var entry = rt.Entry;
        if (!entry.RunsOn(_host.MachineName))
        {
            TakeBackNotice(entry.Name, rt.Record);
            TakeBackLeak(entry.Name, rt.Record);
            rt.StartUnderWay = false;
            rt.OutsideProcessId = null;
            rt.State = await EndAllAsync(rt).ConfigureAwait(false) ? AddonStates.OtherHost : AddonStates.Stopping;
            return;
        }
        if (entry.Outside)
        {
            await ShowOutsideAsync(rt).ConfigureAwait(false);
            return;
        }
        if (!entry.Enabled)
        {
            TakeBackNotice(entry.Name, rt.Record);
            TakeBackLeak(entry.Name, rt.Record);
            ForgetResume(rt);
            rt.Record.RanFingerprint = null; // turned on again, by whatever hand, it runs again
            rt.StartUnderWay = false;
            rt.State = await EndAllAsync(rt).ConfigureAwait(false) ? AddonStates.Disabled : AddonStates.Stopping;
            return;
        }
        if (rt.Record.RunsGuessed && _host.Runner is { Missing: true })
        {
            rt.Record.NoRun();
            ForgetNoWord(rt);
            if (rt.State == AddonStates.Waiting) (rt.State, rt.RetryAt) = (AddonStates.Pending, null);
        }
        if (RunnerOf(rt.Record, rt.Entry) is { } runner)
        {
            if (await StepRunAsync(rt, runner, ct).ConfigureAwait(false)) return;
        }
        else if (rt.EndedUnseen is { } ended)
        {
            rt.EndedUnseen = null; // tman restarts nothing here any more: it is this supervisor's to decide
            Crashed(rt, HowItEnded(ended.ExitCode), ended.Tail, ended.ExitCode);
        }
        switch (rt.State)
        {
            case AddonStates.Running:
                EndExtras(rt);
                return;
            case AddonStates.Unsure when _host.Tagged(_kind.Tag(entry.Name)).Any(p => !_ending.ContainsKey(p.ProcessId)):
                // It is there after all: that settles it.
                rt.Record.StoppedFingerprint = null;
                rt.Record.NotifiedState = null;
                _host.Notice(entry.Name, null, "");
                await StartOrAdoptAsync(rt, ct).ConfigureAwait(false);
                return;
            case var stopped when AddonStates.WaitsForUser(stopped):
                return;
            case AddonStates.Backoff or AddonStates.Waiting when rt.RetryAt is { } at && _time.GetUtcNow() < at:
                return;
            default:
                await StartOrAdoptAsync(rt, ct).ConfigureAwait(false);
                return;
        }
    }

    /// <summary>
    /// A service somebody else starts again: only shown. The terminal it runs in was named by that supervisor
    /// (<c>service.attach</c>); this one starts none and ends none, except a copy of its own from before the entry said so.
    /// </summary>
    private async Task ShowOutsideAsync(Runtime rt)
    {
        if (rt.Record.NotifiedState is not null) TakeBackNotice(rt.Entry.Name, rt.Record); // this supervisor's own; what the program says stands
        TakeBackLeak(rt.Entry.Name, rt.Record);
        rt.StartUnderWay = false;
        rt.ProcessId = null;
        if (RunnerOf(rt.Record, rt.Entry) is not null || _host.Tagged(_kind.Tag(rt.Entry.Name)).Count > 0) await EndAllAsync(rt).ConfigureAwait(false);
        // The newest: a supervisor that replaces one names the new terminal while the old one may still be going.
        var now = _host.Tagged(SupervisedKind.OutsideTag(rt.Entry.Name)) is [.., var newest] ? newest : null;
        rt.State = now is null ? AddonStates.Ended : AddonStates.Running;
        rt.OutsideProcessId = now?.ProcessId;
        rt.StartedAt = now is null ? null : new DateTimeOffset(DateTime.SpecifyKind(now.StartedAt, DateTimeKind.Utc));
        rt.RetryAt = null;
    }

    /// <summary>
    /// The one way an add-on is started: a live process carrying its tag is taken back (the oldest; any other is ended),
    /// and only when there is none is one spawned. A missing command stops it until its entry changes, said once.
    /// </summary>
    private async Task StartOrAdoptAsync(Runtime rt, CancellationToken ct)
    {
        var entry = rt.Entry;
        var tag = _kind.Tag(entry.Name);
        var tagged = _host.Tagged(tag);
        // A copy the supervisor asked to end (a restart whose stop wait ran out) is dying, not the add-on: never taken back.
        var live = tagged.Where(p => !_ending.ContainsKey(p.ProcessId)).ToList();
        if (live.Count == 0 && tagged.Count > 0)
        {
            // Started only once it has gone: two copies at once is what the supervisor exists to prevent.
            rt.State = AddonStates.Stopping;
            ServerLog.Log($"{_kind.Log}: {entry.Name}: an ended copy is still going away; started once it has");
            foreach (var p in tagged) _ = EndAsync(p.ProcessId);
            return;
        }
        if (live.Count > 0)
        {
            var keep = live[0];
            var lateStart = rt.StartUnderWay; // what this start came to, so what it was started with is known
            rt.StartUnderWay = false;
            rt.ProcessId = keep.ProcessId;
            rt.StartedAt = new DateTimeOffset(DateTime.SpecifyKind(keep.StartedAt, DateTimeKind.Utc));
            rt.State = AddonStates.Running;
            rt.RetryAt = null;
            rt.Adopted = true;
            if (rt.Record.ProcessId != keep.ProcessId && !lateStart) (rt.Record.StartedFor, rt.Record.Continued) = (null, false);
            rt.Record.ProcessId = keep.ProcessId;
            if (entry.Restart == RestartRules.Never) rt.Record.RanFingerprint = entry.Fingerprint;
            ServerLog.Log($"{_kind.Log}: {entry.Name}: still running as {keep.ProcessId}; taken back, not started again");
            Watch(keep.ProcessId);
            EndExtras(rt);
            return;
        }

        var program = ProgramOf(entry);
        if (program is null)
        {
            rt.State = AddonStates.Missing;
            rt.RetryAt = null;
            rt.Record.StoppedFingerprint = entry.Fingerprint;
            var shown = AddonRules.ShownArgs([entry.Command])[0];
            SetError(rt, $"{shown} is not on this host");
            ServerLog.Log($"{_kind.Log}: {entry.Name}: {shown} not found; not tried again until its entry changes");
            if (rt.Record.NotifiedFingerprint != entry.Fingerprint || rt.Record.NotifiedState != AddonStates.Missing)
            {
                rt.Record.NotifiedFingerprint = entry.Fingerprint;
                rt.Record.NotifiedState = AddonStates.Missing;
                _host.Notice(entry.Name, $"{_kind.Title} {entry.Name} cannot start",
                    $"Its command `{shown}` is not on this host, so it was not started. It is not tried again until its "
                    + $"entry changes, or until you restart it once it is installed ({_kind.Restart(entry.Name)}).");
            }
            return;
        }

        var secrets = entry.Secrets ?? [];
        if (secrets.Count > 0 && _host.MissingSecrets(secrets) is { Count: > 0 } missing)
        {
            // The window lends a host its secrets while it is connected: after a restart this waits for it, and is no crash.
            rt.State = AddonStates.Waiting;
            rt.RetryAt = _time.GetUtcNow() + AddonRules.DrainRetry;
            SetError(rt, $"waiting for the secret{(missing.Count == 1 ? "" : "s")} {string.Join(", ", missing)}: this host does not hold {(missing.Count == 1 ? "it" : "them")} now");
            return;
        }

        var once = entry.Restart == RestartRules.Never;
        if (once && !rt.StartUnderWay && rt.Record.RanFingerprint == entry.Fingerprint)
        {
            // It ran, and nobody was there to see it end: a server or the computer went away under it.
            EndedForGood(rt, "was running, or may have been, when the session server went away, and is not in a terminal of this one", null, failed: true);
            return;
        }
        var under = _host.Runner is { } tman && GoesUnder(tman, entry) ? tman : null;
        var byRunner = under is { Restarts: true };
        if (!byRunner && under is { RestartsSoon: true })
        {
            rt.State = AddonStates.Waiting;
            rt.RetryAt = _time.GetUtcNow() + TimeSpan.FromSeconds(2);
            return;
        }
        if (byRunner)
        {
            // Written before the start: a server that goes away right after leaves word that a run may live.
            rt.Record.RunsSince ??= _time.GetUtcNow();
            rt.Record.RunsGuessed = false;
            rt.Record.RunId = null;
            rt.Record.RunFor = entry.Fingerprint;
            rt.Record.RunRecycle = under!.Recycles ? entry.Recycle?.Stamp : null;
            if (!Save())
            {
                rt.State = AddonStates.Waiting;
                rt.RetryAt = _time.GetUtcNow() + AddonRules.DrainRetry;
                SetError(rt, "not started: this host could not write down that it ran (is its disk full?)");
                return;
            }
        }
        var args = entry.Args.ToArray();
        var cwd = entry.Cwd is null ? null : AddonRules.ExpandHome(entry.Cwd, _host.Home);
        if (!rt.StartUnderWay)
        {
            var resume = byRunner ? null : ResumeStart(rt);
            if (resume is var (resumed, resumeArgs, resumeCwd)) (program, args, cwd) = (resumed, resumeArgs, resumeCwd ?? cwd);
            rt.Record.Continued = resume is not null;
            rt.Record.StartedFor = entry.Fingerprint;
        }
        if (once)
        {
            rt.Record.RanFingerprint = entry.Fingerprint;
            if (!Save() && !rt.StartUnderWay)
            {
                // Started now, it would run again after a crash of this computer.
                rt.Record.RanFingerprint = null;
                rt.State = AddonStates.Waiting;
                rt.RetryAt = _time.GetUtcNow() + AddonRules.DrainRetry;
                SetError(rt, "not started: this host could not write down that it ran (is its disk full?)");
                return;
            }
        }
        var booking = entry.Service ? new AddonBooking(entry.Cores, entry.MemoryMb, byRunner ? entry.Restart : null, byRunner && under!.Recycles ? entry.Recycle : null) : null;
        try
        {
            var pid = await _host.SpawnAsync(entry.Name, program, args, cwd, tag, booking, secrets, ct, once && rt.StartUnderWay,
                comesBack: _kind.HasRules && ComesBack(entry)).ConfigureAwait(false);
            rt.StartUnderWay = false;
            ForgetResume(rt);
            rt.ProcessId = pid;
            rt.StartedAt = _time.GetUtcNow();
            rt.Restarted = rt.Consecutive > 0;
            rt.State = AddonStates.Running;
            rt.RetryAt = null;
            rt.Adopted = false;
            ForgetNoWord(rt);
            rt.Record.ProcessId = pid;
            rt.Record.Direct = _kind.HasRules && !_host.IsRun(pid) ? pid : null;
            if (rt.Record.Direct is not null) TakeBackLeak(entry.Name, rt.Record); // of a tman run, which this is not
            ServerLog.Log($"{_kind.Log}: {entry.Name}: started as {pid}{(booking is null ? "" : " (service booking)")}: {CommandLog.Name(program, args)}");
            Save(); // which process it is, before anything can end this server
            if (rt.Record.NotifiedState is AddonStates.Missing or AddonStates.Unsure)
            {
                rt.Record.NotifiedState = null;
                _host.Notice(entry.Name, null, "");
            }
            Watch(pid);
        }
        catch (AddonStartDeferred ex)
        {
            // One that is under way may still come to its one run; one that was never made has it yet.
            rt.StartUnderWay = ex.UnderWay;
            if (ex.UnderWay) ForgetResume(rt);
            if (!ex.UnderWay) rt.Record.RanFingerprint = null;
            rt.State = AddonStates.Waiting;
            rt.RetryAt = _time.GetUtcNow() + AddonRules.DrainRetry;
            ServerLog.Log($"{_kind.Log}: {entry.Name}: not started now ({ex.Message}); asked again in {AddonRules.DrainRetry.TotalSeconds:0} s");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (StartUnsureException ex)
        {
            // It may be running without this server holding it. Starting it again by itself could make it two.
            ForgetResume(rt);
            rt.StartUnderWay = false;
            rt.State = AddonStates.Unsure;
            rt.RetryAt = null;
            rt.Record.StoppedFingerprint = entry.Fingerprint;
            SetError(rt, ex.Message);
            ServerLog.Log($"{_kind.Log}: {entry.Name}: it may have been started; not tried again until it is restarted or its entry changes");
            if (rt.Record.NotifiedFingerprint != entry.Fingerprint || rt.Record.NotifiedState != AddonStates.Unsure)
            {
                rt.Record.NotifiedFingerprint = entry.Fingerprint;
                rt.Record.NotifiedState = AddonStates.Unsure;
                _host.Notice(entry.Name, $"{_kind.Title} {entry.Name} may be running",
                    $"{ex.Message} It is not started again by itself. Restart it: {_kind.Restart(entry.Name)}.");
            }
        }
        catch (Exception ex)
        {
            rt.StartUnderWay = false;
            ForgetResume(rt);
            // What the daemon's own handlers answer (InvalidOperationException) is written for clients; anything else is not.
            ServerLog.Log($"{_kind.Log}: {entry.Name}: start failed: {ex.GetType().Name}: {ex.Message}");
            Crashed(rt, ex is InvalidOperationException ? $"could not start: {ex.Message}" : "could not start", null, null);
        }
    }

    /// <summary>The file <paramref name="command"/> names on this host now, as a start would find it; null when there is none.</summary>
    public string? ProgramOf(AddonEntry entry) =>
        _host.Resolve(AddonRules.InFolder(entry.Command, entry.Cwd, _host.Home, OperatingSystem.IsWindows()));

    /// <summary>Whether this daemon is the one that runs it.</summary>
    public bool RunsHere(AddonEntry entry) => entry.RunsOn(_host.MachineName);

    /// <summary>Any other live process carrying the add-on's tag is a second copy: ended, so there is exactly one.</summary>
    private void EndExtras(Runtime rt)
    {
        if (rt.ProcessId is not { } keep) return;
        foreach (var extra in _host.Tagged(_kind.Tag(rt.Entry.Name)))
        {
            if (extra.ProcessId == keep) continue;
            if (!_ending.ContainsKey(extra.ProcessId))
                ServerLog.Log($"{_kind.Log}: {rt.Entry.Name}: a second copy ({extra.ProcessId}) beside {keep}; ending it");
            _ = EndAsync(extra.ProcessId);
        }
    }

    private void Watch(string processId) => _ = Task.Run(async () =>
    {
        try
        {
            var exit = await _host.WaitForExitAsync(processId, _cts.Token).ConfigureAwait(false);
            _exits.Enqueue((processId, exit));
            _wake.Release();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { ServerLog.Log($"{_kind.Log}: watching {processId} failed: {ex.GetType().Name}"); }
    });

    /// <summary>An add-on's process ended. Not asked to and the server is not stopping: a crash.</summary>
    private void OnExit(string processId, AddonExit exit)
    {
        var left = HadToLeave(processId);
        Runtime? rt;
        lock (_addons) rt = _addons.Values.FirstOrDefault(r => r.ProcessId == processId);
        if (rt is null) return; // one it ended itself (a restart, a second copy, a removed entry)
        rt.ProcessId = null;
        rt.Record.ProcessId = null;
        if (left || _host.Stopping || _cts.IsCancellationRequested)
        {
            // Not a crash; if this server goes on after all (a live upgrade that failed), it is simply started again.
            rt.State = AddonStates.Pending;
            return;
        }
        if (exit.ExitCode == 0) ForgetResume(rt); // it was done: the next start is a new one
        if (RunnerOf(rt.Record, rt.Entry) is not null) rt.EndedUnseen = exit; // decided in this pass, with what tman says of the run
        else Crashed(rt, HowItEnded(exit.ExitCode), exit.Tail, exit.ExitCode);
    }

    /// <summary>It ended, and its restart rule says that this is the end: it waits for the user, who is told when it failed.</summary>
    private void EndedForGood(Runtime rt, string how, string? tail, bool failed)
    {
        var name = rt.Entry.Name;
        rt.State = AddonStates.Ended;
        rt.StartedAt = null;
        rt.RetryAt = null;
        rt.Record.StoppedFingerprint = rt.Entry.Fingerprint;
        SetError(rt, how);
        if (AddonRules.LastLines(tail) is { } lines) rt.Record.LastOutput = lines;
        ServerLog.Log($"{_kind.Log}: {name}: {how}; its restart rule is {rt.Entry.Restart}, so it is not started again");
        if (!failed) return;
        rt.Record.NotifiedFingerprint = rt.Entry.Fingerprint;
        rt.Record.NotifiedState = AddonStates.Ended;
        _host.Notice(name, $"{_kind.Title} {name} ended",
            $"`{rt.Entry.CommandLine}` {how}. Its restart rule is `{rt.Entry.Restart}`, so it is not started again. Start it with {_kind.Restart(name)}."
            + LastOutput(rt));
    }

    /// <summary>What it says of itself, while its terminal is one of this server's.</summary>
    private ProgramStatusRecord? WordOf(Runtime rt) => _kind.HasRules && rt.State == AddonStates.Running && rt.ShownProcessId is { } id && _host.WordOf(id) is { } word
        ? word with { Title = Shown(word.Title), Msg = Shown(word.Msg) } : null;

    private static string? Shown(string? text) => text is null ? null : StateSummary.ScreenRedactor.Redact(text);

    /// <summary>How long it must say something else before the notice of its error goes: one that tries again and again is one trouble.</summary>
    internal static readonly TimeSpan ErrorHold = TimeSpan.FromMinutes(1);

    /// <summary>
    /// A service that runs and says it is in error (OSC 7501, not a progress bar) needs the user, once: while the error stands its
    /// notice only says the newest words, and it goes when the service has said something else for a while. One that waits for the user (<c>blocked</c>) is under Needs you as any terminal that does.
    /// </summary>
    private void SayItsError(Runtime rt)
    {
        var word = WordOf(rt);
        var said = word is { State: ProgramStatusProtocol.Error, Source: ProgramStatusProtocol.SourceOsc7501 } ? word.Msg ?? word.Title ?? "It gave no reason." : null;
        if (said is not null) rt.ErrorOverAt = null;
        if (said == rt.Record.SaidError) return;
        if (said is null && _time.GetUtcNow() < (rt.ErrorOverAt ??= _time.GetUtcNow() + ErrorHold)) return;
        var amend = rt.Record.SaidError is not null;
        rt.Record.SaidError = said;
        // A crash loop or a missing command has a notice of its own in this place.
        if (rt.Record.NotifiedState is not null) return;
        if (said is null) _host.Notice(rt.Entry.Name, null, "");
        else _host.Notice(rt.Entry.Name, $"{_kind.Title} {rt.Entry.Name} reports an error",
            $"It said:\n```\n{said.Replace('`', '\'')}\n```\n\nIt still runs. Restart it with {_kind.Restart(rt.Entry.Name)}.", amend);
    }

    private static string LastOutput(Runtime rt) =>
        rt.Record.LastOutput is { } output ? "\n\nIts last output:\n```\n" + output + "\n```" : "";

    private void Crashed(Runtime rt, string error, string? tail, int? exitCode)
    {
        if (!RestartRules.StartsAgain(rt.Entry.Restart, exitCode)) { EndedForGood(rt, error, tail, failed: exitCode != 0); return; }
        var now = _time.GetUtcNow();
        if (rt.StartedAt is { } started && now - started >= AddonRules.StableRun) rt.Consecutive = 0;
        rt.Crashes = AddonRules.InWindow(rt.Crashes.Append(now), now);
        rt.Consecutive++;
        rt.StartedAt = null;
        SetError(rt, error);
        if (AddonRules.LastLines(tail) is { } lines) rt.Record.LastOutput = lines;
        var name = rt.Entry.Name;
        if (AddonRules.IsLoop(rt.Crashes)) { LoopedNow(rt, error, rt.Crashes.Count); return; }
        rt.State = AddonStates.Backoff;
        var wait = AddonRules.Backoff(rt.Consecutive);
        rt.RetryAt = now + wait;
        ServerLog.Log($"{_kind.Log}: {name}: {error}; started again in {wait.TotalSeconds:0} s");
    }

    /// <summary>It keeps crashing: stopped until the user starts it, who is told once.</summary>
    /// <param name="uncounted">tman stopped it, and fewer crashes count now: they are too long ago, or its health command passed in none of its last starts.</param>
    private void LoopedNow(Runtime rt, string error, int crashes, bool uncounted = false)
    {
        var name = rt.Entry.Name;
        rt.State = AddonStates.CrashLoop;
        rt.StartedAt = null;
        rt.RetryAt = null;
        SetError(rt, error);
        rt.Record.StoppedFingerprint = rt.Entry.Fingerprint;
        rt.Record.NotifiedFingerprint = rt.Entry.Fingerprint;
        rt.Record.NotifiedState = AddonStates.CrashLoop;
        ServerLog.Log($"{_kind.Log}: {name}: {error}; {(uncounted ? "a crash loop, says tman" : $"{crashes} times in {AddonRules.CrashWindow.TotalMinutes:0} min")}, stopped");
        if (uncounted)
        {
            _host.Notice(name, $"{_kind.Title} {name} keeps failing",
                $"`{rt.Entry.CommandLine}` kept crashing, or its health command did not pass in {AddonRules.LoopCrashes} starts in a row, so tman stopped it "
                + $"(last: {rt.Record.LastError}). Fix it or its health command, then start it again ({_kind.Restart(name)}).{LastOutput(rt)}");
            return;
        }
        _host.Notice(name, $"{_kind.Title} {name} keeps crashing",
            $"`{rt.Entry.CommandLine}` ended {crashes} times in {AddonRules.CrashWindow.TotalMinutes:0} minutes "
            + $"(last: {error}), so it was stopped. Fix it, then start it again ({_kind.Restart(name)}).{LastOutput(rt)}");
    }

    private void SetError(Runtime rt, string error)
    {
        error = StateSummary.ScreenRedactor.Redact(error);
        rt.Record.LastError = error.Length <= 500 ? error : error[..500];
        rt.Record.LastErrorAt = _time.GetUtcNow();
    }

    /// <summary>
    /// Ends every live copy of an add-on that must not run here, one it never took back included (a server that took over
    /// after it was turned off). True when none is left; false leaves it to the next pass.
    /// </summary>
    private async Task<bool> EndAllAsync(Runtime rt)
    {
        var tag = _kind.Tag(rt.Entry.Name);
        rt.ProcessId = null;
        rt.Record.ProcessId = null;
        rt.StartedAt = null;
        rt.EndedUnseen = null;
        rt.RunCrashes = null;
        rt.LastRun = null;
        // tman first, which gives the program its time to leave: the terminal goes with the run, and is not cut off under it.
        var noRun = await EndRunsAsync(rt.Entry.Name, rt.Record, rt.Entry).ConfigureAwait(false);
        if (noRun == false)
        {
            LetGo(_host.Tagged(tag));
            return false;
        }
        if (noRun == true && rt.Record.RunsSince is not null && rt.Record.LastError != RunUnseen) SetError(rt, RunUnseen);
        foreach (var p in _host.Tagged(tag))
            await EndAsync(p.ProcessId).ConfigureAwait(false);
        return noRun == true && _host.Tagged(tag).Count == 0;
    }

    /// <summary>Asks a process to end, at most once per <see cref="AddonRules.StopRetry"/>, and waits (bounded) for it.</summary>
    private async Task EndAsync(string processId)
    {
        var now = _time.GetUtcNow();
        if (_ending.TryGetValue(processId, out var asked) && now - asked < AddonRules.StopRetry) return;
        _ending[processId] = now;
        await LeavingOf(processId).ConfigureAwait(false);
        ServerLog.Log($"{_kind.Log}: stopping {processId}");
        try
        {
            if (await _host.StopAsync(processId).ConfigureAwait(false)) _ending.TryRemove(processId, out _);
            else ServerLog.Log($"{_kind.Log}: {processId} has not ended; asked again in {AddonRules.StopRetry.TotalSeconds:0} s");
        }
        catch (Exception ex) { ServerLog.Log($"{_kind.Log}: stopping {processId} failed: {ex.GetType().Name}"); }
    }

    private bool Save()
    {
        lock (_addons)
            foreach (var rt in _addons.Values)
            {
                rt.Record.State = rt.State;
                var (text, tone) = AddonRules.Mark(rt.State);
                if (!_kind.HasRules) _host.Mark(rt.Entry.Name, text, text is null ? null : $"{rt.Entry.Name} {text}\n{rt.Record.LastError}\nClick to open Settings > Add-ons", tone);
            }
        return _stateFile.Save(_records);
    }

    // ---- what clients ask -------------------------------------------------------------------------------------------

    public async Task<(IReadOnlyList<AddonView> Addons, IReadOnlyList<string> Problems)> ListAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_readOnce) await ReconcileLockedAsync(force: false, ct).ConfigureAwait(false);
            List<Runtime> outside;
            lock (_addons) outside = _addons.Values.Where(rt => rt.Entry.Outside && RunsHere(rt.Entry)).ToList();
            foreach (var rt in outside) await ShowOutsideAsync(rt).ConfigureAwait(false); // nothing tells this supervisor of its end
            var now = _time.GetUtcNow();
            List<AddonView> views;
            lock (_addons)
                views = _addons.Values.OrderBy(r => r.Entry.Name, StringComparer.OrdinalIgnoreCase).Select(rt => View(rt, now)).ToList();
            return (views, _problems);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Turns an add-on on or off in the file. On starts it over (a stop for a crash loop or missing command ends).</summary>
    public Task<AddonView> SetEnabledAsync(string name, bool enabled, CancellationToken ct = default, AddonExpectation? expected = null) =>
        MutateAsync(name, async rt =>
        {
            var current = Current();
            Expect(current, name, expected);
            if (rt is not null) RefuseOutside(rt.Entry);
            if (_records.TryGetValue(name, out var record) && current.Entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) is { } was)
                record.Know(was with { Enabled = enabled }, _host.MachineName);
            var entries = current.Entries.Select(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase) ? e with { Enabled = enabled } : e).ToList();
            await AddonConfigFile.WriteAsync(_configPath, entries, ct, current.Off, _kind).ConfigureAwait(false);
            if (!enabled || rt is null) return;
            StartOver(rt);
            if (RunnerOf(rt.Record, rt.Entry) is not { Missing: true } gone) return;
            ForgetRuns();
            if (await RunsAsync(gone, fresh: true, ct).ConfigureAwait(false) is null) rt.Record.NoRun(); // the user's own start, as in RestartAsync
        }, ct);

    /// <summary>Ends the running copy (if any) and starts it again now, whatever stopped it.</summary>
    public Task<AddonView> RestartAsync(string name, CancellationToken ct = default) =>
        MutateAsync(name, async rt =>
        {
            if (rt is null) return;
            if (!rt.Entry.Enabled) throw new AddonRefusal("disabled", $"{_kind.Title} '{name}' is turned off; turn it on to start it");
            RefuseOutside(rt.Entry);
            ForgetRuns();
            if (RunnerOf(rt.Record, rt.Entry) is { } runner && await RunsAsync(runner, fresh: true, ct).ConfigureAwait(false) is null)
            {
                if (!runner.Missing) throw new AddonRefusal("no-answer", $"tman does not say now whether '{name}' runs; try again");
                // The user's own word, where nobody can say more: tman is gone, and this one is started without it.
                rt.Record.NoRun();
            }
            await EndAllAsync(rt).ConfigureAwait(false);
            StartOver(rt);
        }, ct);

    /// <summary>Its supervisor starts and stops it: doing either here would be undone, or done twice.</summary>
    private void RefuseOutside(AddonEntry entry)
    {
        if (entry.Outside) throw new AddonRefusal("outside", $"{_kind.Title} '{entry.Name}' is started and stopped by its own supervisor, not by BeagleTerm");
    }

    /// <summary>Adds an entry (or replaces one of that name when <paramref name="replace"/>).</summary>
    public async Task<AddonView> AddAsync(AddonEntry entry, bool replace, CancellationToken ct = default, AddonExpectation? expected = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = Current();
            Expect(current, entry.Name, expected);
            var entries = current.Entries.ToList();
            var at = entries.FindIndex(e => string.Equals(e.Name, entry.Name, StringComparison.OrdinalIgnoreCase));
            if (at >= 0 && !replace) throw new AddonRefusal("exists", $"{_kind.Title} '{entry.Name}' already exists (replace it, or remove it first)");
            if (at < 0 && entries.Count >= _kind.Max) throw new AddonRefusal("too-many", $"At most {_kind.Max} {_kind.Name}s");
            if (at >= 0) entries[at] = entry; else entries.Add(entry);
            await AddonConfigFile.WriteAsync(_configPath, entries, ct, current.Off, _kind).ConfigureAwait(false);
            // One the file did not name is new, whatever a record from before says of its end.
            if (!_records.TryGetValue(entry.Name, out var record)) _records[entry.Name] = record = new AddonRecord();
            else if (at < 0) _records[entry.Name] = record = record.ForNewEntry();
            record.Know(entry, _host.MachineName);
            await ReconcileLockedAsync(force: true, ct).ConfigureAwait(false);
            return ViewOf(entry.Name) ?? throw new AddonRefusal("not-found", $"{_kind.Title} '{entry.Name}' was not read back");
        }
        finally { _gate.Release(); }
    }

    /// <summary>Removes an entry; its running copy is ended.</summary>
    public async Task RemoveAsync(string name, CancellationToken ct = default, AddonExpectation? expected = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = Current();
            Expect(current, name, expected);
            var entries = current.Entries.ToList();
            if (entries.RemoveAll(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) == 0)
                throw new AddonRefusal("not-found", $"No {_kind.Name} named '{name}'");
            await AddonConfigFile.WriteAsync(_configPath, entries, ct, current.Off, _kind).ConfigureAwait(false);
            await ReconcileLockedAsync(force: true, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<AddonView> MutateAsync(string name, Func<Runtime?, Task> change, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_readOnce) await ReconcileLockedAsync(force: false, ct).ConfigureAwait(false);
            if (!Current().Entries.Any(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new AddonRefusal("not-found", $"No {_kind.Name} named '{name}'");
            Runtime? rt;
            lock (_addons) _addons.TryGetValue(name, out rt);
            await change(rt).ConfigureAwait(false);
            await ReconcileLockedAsync(force: true, ct).ConfigureAwait(false);
            return ViewOf(name) ?? throw new AddonRefusal("not-found", $"No {_kind.Name} named '{name}'");
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// The entries as the file has them now. A file with any problem is refused rather than overwritten: rewriting it from
    /// what did read would drop the entry (or the whole text) the user is in the middle of fixing.
    /// </summary>
    private AddonConfig Current()
    {
        var config = AddonConfigFile.Read(_configPath, _kind);
        if (config.Problems.Count > 0 && File.Exists(_configPath))
            throw new AddonRefusal("unreadable", $"{Path.GetFileName(_configPath)} has a problem, so it is not rewritten: {config.Problems[0]}");
        return config;
    }

    /// <summary>Switches one of the other hooked-up things (<see cref="HookedItems.IsSwitchId"/>) on or off on this host.</summary>
    /// <param name="unchanged">Asked under the gate, just before the write: is it still what the user was shown?</param>
    public async Task SetSwitchAsync(string id, bool on, CancellationToken ct = default, Func<Task<bool>>? unchanged = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (unchanged is not null && !await unchanged().ConfigureAwait(false))
                throw new AddonRefusal("changed", "It changed while the user was asked; nothing was switched");
            var current = Current();
            var off = (current.Off ?? []).Where(x => x != id).ToList();
            if (!on)
            {
                if (off.Count >= AddonConfigFile.MaxOff) throw new AddonRefusal("too-many", $"At most {AddonConfigFile.MaxOff} things can be switched off");
                off.Add(id);
            }
            await AddonConfigFile.WriteAsync(_configPath, current.Entries, ct, off, _kind).ConfigureAwait(false);
            await ReconcileLockedAsync(force: true, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// The declared entry of that name, or null when there is none — never null because the file has not been read yet: who may
    /// change an add-on is decided on this answer.
    /// </summary>
    public async Task<AddonEntry?> EntryOfAsync(string name, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return Find(AddonConfigFile.Read(_configPath, _kind), name); }
        finally { _gate.Release(); }
    }

    private static AddonEntry? Find(AddonConfig config, string name) =>
        config.Entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Refuses a change to an entry that is no longer the one the user was shown: checked under the gate, against the file the
    /// change is about to rewrite.
    /// </summary>
    private void Expect(AddonConfig current, string name, AddonExpectation? expected)
    {
        if (expected is { } e && Find(current, name)?.Stamp != e.Stamp)
            throw new AddonRefusal("changed", $"{_kind.Title} '{name}' changed meanwhile; try again");
    }

    /// <summary>What is switched off on this host besides add-ons.</summary>
    public IReadOnlySet<string> Off => _off.ToHashSet(StringComparer.Ordinal);

    private AddonView View(Runtime rt, DateTimeOffset now) => new(rt.Entry.Name, rt.Entry.CommandLine, rt.Entry.Host, rt.Entry.Enabled,
        rt.Entry.Service, rt.State, rt.ShownProcessId, rt.StartedAt, rt.RetryAt, rt.Record.LastError, rt.Record.LastErrorAt, rt.Record.LastOutput,
        rt.RunCrashes ?? AddonRules.InWindow(rt.Crashes, now).Count, rt.Entry, WordOf(rt), rt.Restarted, RecyclingOf(rt));

    private AddonView? ViewOf(string name)
    {
        lock (_addons)
        {
            if (!_addons.TryGetValue(name, out var rt)) return null;
            return View(rt, _time.GetUtcNow());
        }
    }
}
