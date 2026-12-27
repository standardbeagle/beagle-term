namespace BeagleTerm.SessionServer.Addons;

/// <summary>
/// Services on a host whose tman restarts them (<see cref="IServiceRunner"/>). The model is
/// tests/Statewalk/models/checked/service-under-tman.kdl: a run is started only after tman named no live one, a run that
/// outlived an earlier server is the service, and what tman says of a run that ended is the last word on it.
/// <para>That a run may live is remembered (<see cref="AddonRecord.RunsSince"/>), never guessed from what tman can do or say
/// now. A service without that word on a host whose tman does not restart is the supervisor's alone, as an add-on is.</para>
/// </summary>
internal sealed partial class AddonSupervisor
{
    /// <summary>How old tman's listing may be for showing a service; a start and a stop are decided on this pass's own.</summary>
    internal static readonly TimeSpan RunsEvery = TimeSpan.FromSeconds(15);
    /// <summary>How long a tman that did not answer is left alone: asking holds up everything else that is asked of the services.</summary>
    internal static readonly TimeSpan QuietFor = TimeSpan.FromMinutes(1);

    /// <summary>tman's times may be whole seconds: a run started right after its start was written down seems older.</summary>
    private static readonly TimeSpan StampSlack = TimeSpan.FromSeconds(1);

    private const int MaxDoneRuns = 8;

    private const string NoWord = "not started: tman does not say whether it already runs";

    private const string TmanGone = "not started: this host has no tman any more, and a run it was given may still live; start it yourself if none does";

    private const string RunUnseen = "this host has no tman any more: whether the run it was given still lives cannot be seen";

    private IReadOnlyList<ServiceRun>? _runs;
    private DateTimeOffset _runsAt = DateTimeOffset.MinValue;
    private long _pass;
    private long _runsPass = -1;
    /// <summary>The pass in which a stop was not done in its time: the others of that pass are not waited for.</summary>
    private long _slowStopPass = -1;
    /// <summary>Runs asked to stop, and when: dying, never shown as the service, and asked again every <see cref="AddonRules.StopRetry"/>.</summary>
    private readonly Dictionary<string, DateTimeOffset> _endingRuns = new(StringComparer.Ordinal);

    /// <summary>The runner that has a word on this service: it restarts what is started now, or a run it was given may still live.</summary>
    /// <param name="entry">Null for a service the file does not name any more.</param>
    private IServiceRunner? RunnerOf(AddonRecord record, AddonEntry? entry) =>
        _kind.HasRules && _host.Runner is { } r && (record.RunsSince is not null || (r.Restarts && GoesUnder(r, entry))) ? r : null;

    private bool GoesUnder(IServiceRunner runner, AddonEntry? entry) =>
        _kind.HasRules && entry is { Service: true } && runner.Takes(entry.Command, entry.Args);

    private void ForgetRuns()
    {
        _runsAt = DateTimeOffset.MinValue;
        _runsPass = -1;
    }

    /// <param name="fresh">Asked in this pass, once for all services: nobody but this supervisor starts one of its runs.</param>
    private async Task<IReadOnlyList<ServiceRun>?> RunsAsync(IServiceRunner runner, bool fresh, CancellationToken ct)
    {
        if (_runsPass == _pass) return _runs;
        var age = _time.GetUtcNow() - _runsAt;
        if (_runs is null ? age < QuietFor : !fresh && age < RunsEvery) return _runs;
        _runs = await runner.ListAsync(ct).ConfigureAwait(false);
        _runsAt = _time.GetUtcNow(); // when it answered: one that took its whole time is not old already
        _runsPass = _pass;
        if (_runs is { } runs)
            foreach (var gone in _endingRuns.Keys.Where(id => !runs.Any(r => r.Live && r.Id == id)).ToList()) _endingRuns.Remove(gone);
        return _runs;
    }

    private static List<ServiceRun> LiveOf(IReadOnlyList<ServiceRun> runs, string runName) =>
        runs.Where(r => r.Live && string.Equals(r.Name, runName, StringComparison.Ordinal)).OrderBy(r => r.StartedAt).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();

    /// <summary>
    /// What tman says of the service now. True when that settles this pass; false when the supervisor goes on: to start it, or
    /// with a copy that is not under tman's care (one started directly, or that tman has not listed yet).
    /// </summary>
    private async Task<bool> StepRunAsync(Runtime rt, IServiceRunner runner, CancellationToken ct)
    {
        var tagged = _host.Tagged(_kind.Tag(rt.Entry.Name)).Where(p => !_ending.ContainsKey(p.ProcessId)).ToList();
        var due = !AddonStates.WaitsForUser(rt.State) && rt.State != AddonStates.Running && !(rt.RetryAt is { } at && _time.GetUtcNow() < at);
        // A program that ended, and one about to be started, are decided on what is true now.
        var runs = await RunsAsync(runner, fresh: due || rt.EndedUnseen is not null, ct).ConfigureAwait(false);
        if (runs is null)
        {
            if (tagged.Count > 0) return false;
            if (!due && rt.EndedUnseen is null)
            {
                if (runner.Missing && rt.State == AddonStates.Running && rt.Record.LastError != RunUnseen) SetError(rt, RunUnseen);
                return true;
            }
            rt.State = AddonStates.Waiting;
            rt.RetryAt = _time.GetUtcNow() + AddonRules.DrainRetry;
            SetError(rt, runner.Missing ? TmanGone : NoWord);
            return true;
        }
        var name = runner.RunName(rt.Entry.Name);
        var live = LiveOf(runs, name);
        if (live.Count > 0 && rt.Record.Direct is { } own && tagged.Any(p => p.ProcessId == own))
        {
            // Started without tman, when nobody could say that this run lives: the copy in hand stays.
            foreach (var run in live)
            {
                Done(rt.Record, run.Id);
                _ = StopRunAsync(runner, run, wait: false);
            }
            return false;
        }
        if (live.Count > 0)
        {
            // One that a server asked to stop, this or the last, is not the service any more: the stop is carried through.
            var kept = live.FirstOrDefault(r => !_endingRuns.ContainsKey(r.Id) && rt.Record.DoneRuns?.Contains(r.Id) != true);
            // It waits to start a program its entry does not name any more: the entry of now is started instead.
            var outdated = kept is { Supervised.State: "waiting-to-restart" } && rt.Record.RunFor is { } made && made != rt.Entry.Fingerprint;
            foreach (var run in live.Where(r => r != kept || outdated))
            {
                if (kept is not null && run != kept && !_endingRuns.ContainsKey(run.Id)) ServerLog.Log($"{_kind.Log}: {rt.Entry.Name}: a second run ({run.Id}) beside {kept.Id}; stopping it");
                _ = StopRunAsync(runner, run, wait: false);
            }
            if (kept is not null && !outdated)
            {
                if (live.Count > 1) LetGo(tagged.Skip(1)); // of a run that has its grace now
                Show(rt, kept, tagged);
                return true;
            }
            foreach (var run in live) Done(rt.Record, run.Id);
            LetGo(tagged);
            rt.ProcessId = rt.Record.ProcessId = null; // its end is no crash
            rt.State = AddonStates.Stopping; // started again once it has gone
            rt.RetryAt = null;
            return true;
        }
        if (tagged.Count > 0) return false;
        var ended = rt.EndedUnseen;
        // Its terminal has gone and what it answered is on its way here: that decides, not the gap.
        if (ended is null && rt.ProcessId is not null) return true;

        // Only a run made since this configuration was first started speaks for it: tman keeps a day of others.
        var mine = AddonStates.WaitsForUser(rt.State) || rt.Record.RunsSince is not { } since ? []
            : runs.Where(r => !r.Live && r.Name == name && (r.Id == rt.Record.RunId || (r.StartedAt >= since - StampSlack && rt.Record.DoneRuns?.Contains(r.Id) != true))).ToList();
        var last = mine.FirstOrDefault(r => r.Id == rt.Record.RunId) ?? mine.MaxBy(r => r.StartedAt);
        var news = last is not null || ended is not null || rt.Record.RunsSince is not null || rt.State is AddonStates.Running or AddonStates.Stopping;
        if (!news) return false;
        rt.EndedUnseen = null;
        rt.ProcessId = rt.Record.ProcessId = null;
        rt.RunCrashes = null;
        rt.Record.NoRun(); // tman named no live run, and what it says of the last is decided on here, once
        TakeBackLeak(rt.Entry.Name, rt.Record); // it was of a program that runs
        if (rt.LastRun is { } gone) rt.LastRun = gone with { Leak = null };
        if (last is not null)
        {
            Done(rt.Record, last.Id);
            Settle(rt, last, ended);
        }
        else if (ended is not null) Crashed(rt, HowItEnded(ended.ExitCode), ended.Tail, ended.ExitCode); // tman ran nothing (it refused the start), or this was no run of its
        else if (rt.State is AddonStates.Running or AddonStates.Stopping) rt.State = AddonStates.Pending;
        Save();
        return false;
    }

    /// <summary>A live run is the service, whichever server started it and whether or not its terminal is one of this server's.</summary>
    private void Show(Runtime rt, ServiceRun run, List<AddonProcess> tagged)
    {
        var s = run.Supervised;
        if (rt.Record.NotifiedState is not null) TakeBackNotice(rt.Entry.Name, rt.Record);
        rt.Record.StoppedFingerprint = null;
        // It is the service, whenever it was started: how it ends is the last word on it.
        if (rt.Record.RunsSince is not { } since || since > run.StartedAt) rt.Record.RunsSince = run.StartedAt;
        rt.Record.RunsGuessed = false;
        rt.Record.RunId = run.Id;
        if (rt.Entry.Restart == RestartRules.Never) rt.Record.RanFingerprint = rt.Entry.Fingerprint;
        rt.StartUnderWay = false;
        rt.EndedUnseen = null;
        rt.State = s?.State switch
        {
            "waiting-to-restart" or "crash-looping" => AddonStates.Backoff,
            // Between two copies: a moment, or a wait when the recycling counted as a crash.
            "recycling" when s.RestartAt > _time.GetUtcNow() => AddonStates.Backoff,
            "stopping" => AddonStates.Stopping,
            _ => AddonStates.Running,
        };
        rt.RetryAt = rt.State == AddonStates.Backoff && s?.RestartAt is { } at && at > _time.GetUtcNow() ? at : null;
        // One run holds every copy tman starts. An older tman does not say when it started this one: soon after the last had ended.
        var again = rt.State == AddonStates.Running && s?.LastExitAt > run.StartedAt;
        rt.Restarted = again && !s!.WasRecycled;
        rt.StartedAt = again ? run.CopyStartedAt ?? s!.LastExitAt : run.StartedAt;
        rt.RunCrashes = s?.Crashes;
        rt.LastRun = s;
        SayItsLeak(rt, run);
        ForgetNoWord(rt);
        if (s is { WasRecycled: false, LastExitAt: { } when } && when != rt.Record.LastErrorAt)
        {
            SetError(rt, HowItEnded(s));
            rt.Record.LastErrorAt = when;
            if (AddonRules.LastLines(s.LastOutput) is { } lines) rt.Record.LastOutput = lines;
        }
        // A terminal that has just gone stays its own until its end was seen (OnExit).
        if (tagged.FirstOrDefault()?.ProcessId is { } terminal && terminal != rt.ProcessId)
        {
            Watch(terminal);
            rt.ProcessId = rt.Record.ProcessId = terminal;
        }
        // The same terminal, another copy of the program: tman started it again.
        if (s?.LastExitAt is { } ended && rt.ProcessId is { } shown) _host.ForgetWords(shown, run.CopyStartedAt ?? ended);
        EndExtras(rt);
    }

    private static void ForgetNoWord(Runtime rt)
    {
        if (rt.Record.LastError is NoWord or TmanGone or RunUnseen) (rt.Record.LastError, rt.Record.LastErrorAt) = (null, null);
    }

    /// <summary>What became of a run that ended while the service was wanted.</summary>
    /// <param name="seen">How its terminal ended; null when it ended while no server was there.</param>
    private void Settle(Runtime rt, ServiceRun run, AddonExit? seen)
    {
        var s = run.Supervised;
        var code = s?.LastExitCode ?? run.ExitCode;
        if (s is not null) rt.LastRun = s with { Leak = null };
        if (AddonRules.LastLines(s?.LastOutput) is { } lines) rt.Record.LastOutput = lines;
        // Its entry was changed since: how a run of the old one ended counts as one crash, and no more, of the new.
        var outdated = rt.Record.RunFor is { } made && made != rt.Entry.Fingerprint;
        if (s?.State == "stopped") EndedForGood(rt, "was stopped through tman", null, failed: false);
        else if (!outdated && (run.CrashLoop || s?.State == "crash-looping"))
        {
            rt.RunCrashes = Math.Max(s?.Crashes ?? 0, AddonRules.LoopCrashes);
            LoopedNow(rt, s is null ? HowItEnded(code) : HowItEnded(s with { LastExitCode = code }), rt.RunCrashes.Value,
                uncounted: rt.Entry.Recycle?.Health is not null && s?.Crashes < AddonRules.LoopCrashes);
        }
        // tman itself was ended: the program had no say in it, and it is started again. With no server there that is what a
        // stop of the server or of the machine does, and no crash; a run whose rule is never stays down (StartOrAdoptAsync).
        else if (run.Cut || (code ?? seen?.ExitCode) is null)
        {
            if (seen is not null) Crashed(rt, "ended with its tman run", null, null);
            else (rt.State, rt.RetryAt) = (AddonStates.Pending, null);
        }
        else Crashed(rt, HowItEnded(code ?? seen?.ExitCode), null, code ?? seen?.ExitCode); // by the rule of now
    }

    /// <summary>One without a code (tman ended it, or it is not known): tman's reason says more.</summary>
    private static string HowItEnded(SupervisedRun s) =>
        s.LastExitCode is null && Shown(s.LastExitReason) is { Length: > 0 } why ? "ended: " + AddonEntry.ShownText(why, 300) : HowItEnded(s.LastExitCode);

    /// <summary>
    /// tman recycled it for its memory again and again: said once for each such time, and taken back when tman does not say so any
    /// more, and when the run is over.
    /// </summary>
    private void SayItsLeak(Runtime rt, ServiceRun run)
    {
        if (run.Supervised?.Leak is not { } leak)
        {
            TakeBackLeak(rt.Entry.Name, rt.Record);
            return;
        }
        var key = $"{run.Id} {leak.At.UtcDateTime:O}";
        if (rt.Record.SaidLeak == key) return;
        rt.Record.SaidLeak = key;
        var name = rt.Entry.Name;
        ServerLog.Log($"{_kind.Log}: {name}: tman says that it leaks memory");
        _host.LeakNotice(name, $"{_kind.Title} {name} seems to leak memory",
            "It was recycled three times within a day because its memory grew too much."
            + (leak.MbPerHour is { } rate ? FormattableString.Invariant($" It grew by about {rate:0.#} MB an hour.") : "")
            + (run.Supervised.LastRecycle?.MemBeforeMb is { } before ? FormattableString.Invariant($" It held {before} MB when it was last recycled.") : "")
            + $"\n\nIt still runs, and tman goes on recycling it. Fix the leak, then restart it with {_kind.Restart(name)}.");
    }

    private void TakeBackLeak(string name, AddonRecord record)
    {
        if (record.SaidLeak is null) return;
        record.SaidLeak = null;
        _host.LeakNotice(name, null, "");
    }

    private RecycleView? RecyclingOf(Runtime rt)
    {
        if (!_kind.HasRules) return null;
        var run = rt.LastRun is { } r && (r.Recycles > 0 || r.LastRecycle is not null || r.Leak is not null) ? r : null;
        if (rt.Entry.Recycle is not { } rules || !RunsHere(rt.Entry)) return run is null ? null : new RecycleView(null, run);
        var can = _host.Runner is { Recycles: true } runner && GoesUnder(runner, rt.Entry);
        // What runs now tells more than what a start would do.
        var underTman = rt.Record is { RunsSince: not null, Direct: null };
        var given = underTman && rt.Record.RunRecycle == rules.Stamp;
        var runs = rt.State == AddonStates.Running || (rt.State == AddonStates.Backoff && underTman);
        return new RecycleView(given ? RecycleView.On : !can ? RecycleView.NeedsTman
            : runs ? RecycleView.NextStart : RecycleView.On, run);
    }

    private static string HowItEnded(int? exitCode) => exitCode is { } code ? $"exited with code {code}" : "ended";

    /// <summary>What tman tells of this run's end is no word on the service any more, also to the next server.</summary>
    private static void Done(AddonRecord record, string runId)
    {
        if (record.RunId == runId) record.RunId = null;
        var done = record.DoneRuns ??= [];
        if (done.Contains(runId)) return;
        done.Add(runId);
        if (done.Count > MaxDoneRuns) done.RemoveAt(0);
    }

    /// <summary>Terminals that go with the run that was asked to stop: never taken back, and not cut off in its grace.</summary>
    private void LetGo(IEnumerable<AddonProcess> terminals)
    {
        foreach (var p in terminals) _ending.TryAdd(p.ProcessId, _time.GetUtcNow());
    }

    /// <summary>Asks a run to stop, at most once per <see cref="AddonRules.StopRetry"/>: one that was not done is asked again.</summary>
    /// <param name="wait">False leaves it to go on by itself; the next pass sees what came of it.</param>
    private async Task StopRunAsync(IServiceRunner runner, ServiceRun run, bool wait)
    {
        var now = _time.GetUtcNow();
        if (_endingRuns.TryGetValue(run.Id, out var asked) && now - asked < AddonRules.StopRetry) return;
        _endingRuns[run.Id] = now;
        ServerLog.Log($"{_kind.Log}: stopping tman run {run.Id}");
        var stop = StopAsync();
        if (!wait) return;
        if (!await stop.ConfigureAwait(false)) _slowStopPass = _pass;
        ForgetRuns();

        async Task<bool> StopAsync()
        {
            var done = false;
            try { done = await runner.StopAsync(run.Id, _cts.Token).ConfigureAwait(false); }
            catch (Exception ex) { if (!_cts.IsCancellationRequested) ServerLog.Log($"{_kind.Log}: stopping tman run {run.Id} failed: {ex.GetType().Name}"); }
            if (!done) ServerLog.Log($"{_kind.Log}: tman run {run.Id} has not ended; asked again in {AddonRules.StopRetry.TotalSeconds:0} s");
            return done;
        }
    }

    /// <summary>
    /// Stops every live run of a service. True when tman names none any more, or is gone itself: the stop is then all that can be
    /// done, and the record keeps that a run may live. Null when tman does not say.
    /// </summary>
    private async Task<bool?> EndRunsAsync(string service, AddonRecord record, AddonEntry? entry)
    {
        if (RunnerOf(record, entry) is not { } runner) return true;
        var name = runner.RunName(service);
        // With no run known to be there, one made by something else is still found, a little later.
        if (await RunsAsync(runner, fresh: record.RunsSince is not null, _cts.Token).ConfigureAwait(false) is not { } runs) return runner.Missing ? true : null;
        var live = LiveOf(runs, name);
        if (live.Count > 0)
        {
            record.RunsSince ??= live[0].StartedAt;
            foreach (var run in live) Done(record, run.Id);
            Save();
            foreach (var run in live) await StopRunAsync(runner, run, wait: _slowStopPass != _pass).ConfigureAwait(false);
            if (await RunsAsync(runner, fresh: true, _cts.Token).ConfigureAwait(false) is not { } left) return null;
            if (LiveOf(left, name).Count > 0) return false;
        }
        record.NoRun();
        return true;
    }

    /// <summary>The runs of services the file does not name any more: only those this server's records know, never a stranger's.</summary>
    private async Task EndUndeclaredRunsAsync()
    {
        if (!_kind.HasRules || _host.Runner is null || _declared is not { } declared || _host.Stopping) return;
        foreach (var (name, record) in _records.Where(r => !declared.Contains(_kind.Tag(r.Key))).ToList())
        {
            var gone = await EndRunsAsync(name, record, null).ConfigureAwait(false);
            if (gone == false) LetGo(_host.Tagged(_kind.Tag(name)));
            if (gone == true && record.Removed) _records.Remove(name);
        }
    }
}
