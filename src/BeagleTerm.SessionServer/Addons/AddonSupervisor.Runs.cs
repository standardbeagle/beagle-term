namespace BeagleTerm.SessionServer.Addons;

/// <summary>
/// Services on a host whose tman restarts them (<see cref="IServiceRunner"/>). The model is
/// tests/Statewalk/models/checked/service-under-tman.kdl: a run is started only after tman named no live one, a run that
/// outlived an earlier server is the service, and what tman says of a run that ended is the last word on it.
/// </summary>
internal sealed partial class AddonSupervisor
{
    /// <summary>How old tman's listing may be for showing a service; before a start or a stop it is always asked for anew.</summary>
    internal static readonly TimeSpan RunsEvery = TimeSpan.FromSeconds(15);

    private IReadOnlyList<ServiceRun>? _runs;
    private DateTimeOffset _runsAt = DateTimeOffset.MinValue;
    /// <summary>Runs asked to stop: dying, never shown as the service.</summary>
    private readonly HashSet<string> _endingRuns = new(StringComparer.Ordinal);

    /// <summary>The runner that restarts this list's programs here. Add-ons are still the supervisor's own.</summary>
    private IServiceRunner? Runner => _kind.HasRules && _host.Runner is { Mode: not RunnerMode.None } r ? r : null;

    private void ForgetRuns() => _runsAt = DateTimeOffset.MinValue;

    private async Task<IReadOnlyList<ServiceRun>?> RunsAsync(IServiceRunner runner, bool fresh, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (!fresh && now - _runsAt < RunsEvery) return _runs;
        _runs = runner.Mode == RunnerMode.Ready ? await runner.ListAsync(ct).ConfigureAwait(false) : null;
        _runsAt = now;
        if (_runs is { } runs) _endingRuns.RemoveWhere(id => !runs.Any(r => r.Live && r.Id == id));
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
            if (AddonStates.WaitsForUser(rt.State) || rt.State is AddonStates.Running or AddonStates.Backoff) return true;
            rt.State = AddonStates.Waiting;
            rt.RetryAt = _time.GetUtcNow() + AddonRules.DrainRetry;
            SetError(rt, "not started: tman does not say whether it already runs");
            return true;
        }
        var name = runner.RunName(rt.Entry.Name);
        var live = LiveOf(runs, name);
        if (live.Count > 0)
        {
            var kept = live.FirstOrDefault(r => !_endingRuns.Contains(r.Id));
            if (kept is null)
            {
                rt.State = AddonStates.Stopping; // started again once it has gone
                rt.RetryAt = null;
                ForgetRuns();
                return true;
            }
            foreach (var extra in live.Where(r => r != kept && _endingRuns.Add(r.Id)))
            {
                ServerLog.Log($"{_kind.Log}: {rt.Entry.Name}: a second run ({extra.Id}) beside {kept.Id}; stopping it");
                await runner.StopAsync(extra.Id, ct).ConfigureAwait(false);
            }
            Show(rt, kept, tagged);
            return true;
        }
        if (tagged.Count > 0) return false;

        // Only a run made since this configuration was first started speaks for it: tman keeps a day of others.
        var last = !AddonStates.WaitsForUser(rt.State) && rt.Record.RunsSince is { } since
            ? runs.Where(r => !r.Live && r.Name == name && r.StartedAt >= since && r.Id != rt.Record.SettledRun).MaxBy(r => r.StartedAt)
            : null;
        var ended = rt.EndedUnseen;
        rt.EndedUnseen = null;
        if (last is not null)
        {
            rt.Record.SettledRun = last.Id;
            Settle(rt, last, seen: ended is not null);
            Save();
        }
        else if (ended is not null) Crashed(rt, HowItEnded(ended.ExitCode), ended.Tail, ended.ExitCode); // tman ran nothing (it refused the start), or this was no run of its
        else if (rt.State == AddonStates.Running) rt.State = AddonStates.Pending;
        return false;
    }

    /// <summary>A live run is the service, whichever server started it and whether or not its terminal is one of this server's.</summary>
    private void Show(Runtime rt, ServiceRun run, List<AddonProcess> tagged)
    {
        var s = run.Supervised;
        if (rt.Record.NotifiedState is not null) TakeBackNotice(rt.Entry.Name, rt.Record);
        rt.Record.StoppedFingerprint = null;
        rt.Record.RunsSince ??= run.StartedAt;
        if (rt.Entry.Restart == RestartRules.Never) rt.Record.RanFingerprint = rt.Entry.Fingerprint;
        rt.StartUnderWay = false;
        rt.EndedUnseen = null;
        rt.State = s?.State switch
        {
            "waiting-to-restart" or "crash-looping" => AddonStates.Backoff,
            "stopping" => AddonStates.Stopping,
            _ => AddonStates.Running,
        };
        rt.RetryAt = rt.State == AddonStates.Backoff && s?.RestartAt is { } at && at > _time.GetUtcNow() ? at : null;
        rt.StartedAt = run.StartedAt;
        rt.RunCrashes = s?.Crashes;
        if (s is { LastExitAt: { } when } && when != rt.Record.LastErrorAt)
        {
            rt.Record.LastError = HowItEnded(s.LastExitCode);
            rt.Record.LastErrorAt = when;
            if (AddonRules.LastLines(s.LastOutput) is { } lines) rt.Record.LastOutput = lines;
        }
        var terminal = tagged.FirstOrDefault()?.ProcessId;
        if (terminal is not null && terminal != rt.ProcessId) Watch(terminal);
        rt.ProcessId = rt.Record.ProcessId = terminal;
        EndExtras(rt);
    }

    /// <summary>What became of a run that ended while the service was wanted.</summary>
    /// <param name="seen">It ended under this server, not while none was there.</param>
    private void Settle(Runtime rt, ServiceRun run, bool seen)
    {
        var s = run.Supervised;
        rt.ProcessId = rt.Record.ProcessId = null;
        rt.RunCrashes = null;
        var code = s?.LastExitCode ?? run.ExitCode;
        if (AddonRules.LastLines(s?.LastOutput) is { } lines) rt.Record.LastOutput = lines;
        if (run.CrashLoop || s?.State == "crash-looping") LoopedNow(rt, HowItEnded(code), Math.Max(s?.Crashes ?? 0, AddonRules.LoopCrashes));
        else if (s?.State == "stopped") EndedForGood(rt, "was stopped through tman", null, failed: false);
        // tman itself was ended: the program had no say in it, and it is started again. With no server there that is what a
        // stop of the server or of the machine does, and no crash; a run whose rule is never stays down (StartOrAdoptAsync).
        else if (s is null || run.Cut || run.ExitCode is null)
        {
            if (seen) Crashed(rt, "ended with its tman run", null, null);
            else (rt.State, rt.RetryAt) = (AddonStates.Pending, null);
        }
        else EndedForGood(rt, HowItEnded(code), null, failed: code != 0);
    }

    private static string HowItEnded(int? exitCode) => exitCode is { } code ? $"exited with code {code}" : "ended";

    /// <summary>Stops every live run of a service; true when tman names none any more. No answer is no: it is asked again.</summary>
    private async Task<bool> EndRunsAsync(string service)
    {
        if (Runner is not { } runner) return true;
        var name = runner.RunName(service);
        if (await RunsAsync(runner, fresh: false, _cts.Token).ConfigureAwait(false) is not { } runs) return false;
        var live = LiveOf(runs, name);
        if (live.Count == 0) return true;
        foreach (var run in live)
        {
            _endingRuns.Add(run.Id);
            ServerLog.Log($"{_kind.Log}: {service}: stopping its tman run {run.Id}");
            await runner.StopAsync(run.Id, _cts.Token).ConfigureAwait(false);
        }
        return await RunsAsync(runner, fresh: true, _cts.Token).ConfigureAwait(false) is { } left && LiveOf(left, name).Count == 0;
    }

    /// <summary>The runs of services the file does not name any more: only those this server's records know, never a stranger's.</summary>
    private async Task EndUndeclaredRunsAsync()
    {
        if (Runner is null || _declared is not { } declared || _host.Stopping) return;
        foreach (var name in _records.Keys.Where(n => !declared.Contains(_kind.Tag(n))).ToList())
            if (await EndRunsAsync(name).ConfigureAwait(false) && _records[name].Removed) _records.Remove(name);
    }
}
