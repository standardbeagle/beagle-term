using System.Text.Json;
using BeagleTerm.SessionServer.HostDuties;

namespace BeagleTerm.SessionServer.Containers;

/// <summary>Where a container is now.</summary>
internal enum ContainerPresence { Running, Stopped, Gone, Unreadable }

/// <summary>What one look at the runtime gave. <c>Running</c> null: it is there and did not say.</summary>
internal sealed record ContainerReading(bool Installed, IReadOnlyList<ContainerFacts>? Running);

/// <summary>The host operations the duty needs, so every decision is tested on a fake runtime.</summary>
internal interface IContainerHost
{
    Task<ContainerReading> ReadAsync(CancellationToken ct);
    ContainerUse Use(ContainerFacts container);
    /// <summary>Null when the process table can't be read.</summary>
    IReadOnlyList<ContainerClient>? Clients();
    Task<ContainerPresence> PresenceAsync(string id, CancellationToken ct);
    /// <summary>Null when it worked, else why not.</summary>
    Task<string?> SetRestartAsync(string id, string policy, CancellationToken ct);
    Task<string?> StopAsync(string id, CancellationToken ct);
    Task<string?> StartAsync(string id, CancellationToken ct);
    /// <summary>Its health check passes, or it has none and runs. Null: not yet.</summary>
    Task<bool?> ReadyAsync(string id, CancellationToken ct);
}

/// <summary>What a pass makes of one group of containers, as the RPC, <c>bctl</c> and the Fleet panel show it.</summary>
/// <param name="State"><c>used</c>, <c>idle</c> (unused, not for long enough), <c>due</c> (a pass stops it), <c>stays</c> or <c>unproven</c>.</param>
internal sealed record ContainerRow(string Group, IReadOnlyList<string> Containers, string State, string Why, double IdleMinutes);

internal sealed record ContainerLook(DateTimeOffset At, bool Installed, string? Problem, IReadOnlyList<ContainerRow> Rows);

/// <summary>
/// The host duty that stops containers nobody uses and starts them when they are needed
/// (docs/features/container-idle-stop.md; model: tests/Statewalk/models/container-idle-stop.kdl). It stops, and never removes.
/// Which may be stopped and what counts as use is <see cref="ContainerRules"/>; the mode and the passes are the
/// <see cref="HostDuty"/>'s. Here is the order of things:
///
/// <list type="bullet">
/// <item>A group unused for <see cref="ContainerSettings.IdleFor"/>, seen so at every look between, is due. How long is kept in
/// memory only: after a restart of the server it counts anew, which can only keep a container longer.</item>
/// <item>A stop is written down first (<see cref="ContainerStopLog"/>), then done, then marked done. One that was cut off is
/// finished by the next pass if the group is still quiet, and taken back if it is used.</item>
/// <item>Each stop has a fresh look before it, so nothing is stopped on what was true some stops ago.</item>
/// </list>
/// </summary>
internal sealed class ContainerIdleStop : IDisposable
{
    internal const string EnvVar = "BEAGLE_CONTAINER_STOP";
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);
    /// <summary>Less than the minute of silence after which a client gives up.</summary>
    internal static readonly TimeSpan ReadyWithin = TimeSpan.FromSeconds(45);
    internal const int DefaultLimit = 5, MostLimit = 50;
    private static readonly string[] RestartsByItself = ["always", "unless-stopped"];

    private readonly IContainerHost _host;
    private readonly Func<ContainerSettings> _settings;
    private readonly TimeProvider _time;
    private readonly HostDuty _duty;
    private readonly ContainerStopLog _log;
    private readonly SemaphoreSlim _looking = new(1, 1);
    private readonly Dictionary<string, Clock> _clocks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    private volatile int _limit;

    /// <summary>When a group was last used, and the two readings of its processor time that the next is held against.</summary>
    private sealed record Clock(DateTimeOffset UsedAt, (double Seconds, DateTimeOffset At)? Before = null, (double Seconds, DateTimeOffset At)? Last = null);

    private sealed record Judged(ContainerGroup Group, ContainerVerdict? Verdict, TimeSpan Idle, bool Due);

    private sealed record Found(DateTimeOffset At, ContainerReading Reading, IReadOnlyList<Judged> Groups, IReadOnlyList<LiveRun>? Runs);

    public ContainerIdleStop(IContainerHost host, Func<ContainerSettings> settings, string? settingsPath = null, string? logPath = null,
        TimeProvider? time = null, string? envMode = null, Func<bool>? handedOver = null)
    {
        _host = host;
        _settings = settings;
        _time = time ?? TimeProvider.System;
        _duty = new HostDuty("containers", HostDutyMode.Report, envMode, settingsPath, _time, handedOver) { AddSettings = s => s["limit"] = _limit };
        _limit = _duty.Saved.TryGetProperty("limit", out var saved) && saved.ValueKind == JsonValueKind.Number && saved.TryGetInt32(out var limit)
            && limit is >= 1 and <= MostLimit ? limit : DefaultLimit;
        _log = new ContainerStopLog(logPath);
        if (_log.Problem is { } problem) Log(problem);
    }

    /// <summary>The live runs and bookings of this host, from whatever schedules them; null from it: they can't be read. Unset: nothing does.</summary>
    public Func<CancellationToken, Task<IReadOnlyList<LiveRun>?>>? LiveRuns { get; set; }

    /// <summary>Why the settings file does not count, for the user; null when it does.</summary>
    public Func<string?> SettingsProblem { get; init; } = static () => null;

    public HostDutyMode Mode => _duty.Mode;
    public bool PinnedByEnvironment => _duty.PinnedByEnvironment;
    public int Limit => _limit;
    public TimeSpan IdleFor => _settings().IdleFor;
    public IReadOnlyList<ContainerStop> Stops => _log.All;

    public void Start() => _duty.Start(Interval, PassAsync);

    public Task<bool> SetModeAsync(HostDutyMode mode, CancellationToken ct = default) => _duty.SetModeAsync(mode, ct);

    /// <summary>How many groups one pass may stop.</summary>
    public Task<bool> SetLimitAsync(int limit, CancellationToken ct = default)
    {
        _limit = Math.Clamp(limit, 1, MostLimit);
        return _duty.SaveAsync(ct);
    }

    /// <summary>What a pass would make of every running container now. Stops and starts nothing.</summary>
    public async Task<ContainerLook> LookAsync(CancellationToken ct)
    {
        var found = await FindAsync(ct).ConfigureAwait(false);
        var problem = _log.Problem ?? SettingsProblem() ?? (found.Reading is { Installed: true, Running: null } ? "the container runtime does not say what runs" : null);
        return new ContainerLook(found.At, found.Reading.Installed, problem, [.. found.Groups.Select(Row)]);
    }

    private static ContainerRow Row(Judged j)
    {
        var (state, why) = j switch
        {
            { Group.Stays: { } stays } => (j.Group.Unproven ? "unproven" : "stays", stays),
            { Verdict: { Kind: ContainerVerdictKind.Unproven } v } => ("unproven", v.Why),
            { Verdict: { Kind: ContainerVerdictKind.Used } v } => ("used", v.Why),
            { Due: true, Verdict: { } v } => ("due", v.Why),
            _ => ("idle", j.Verdict!.Why),
        };
        return new ContainerRow(j.Group.Key, [.. j.Group.Members.Select(m => m.Name)], state, why, Math.Round(j.Idle.TotalMinutes, 1));
    }

    /// <summary>One pass by the mode: settle what is open, start what a run needs, then stop, or report, what is due.</summary>
    public Task<IReadOnlyList<ContainerStop>> PassAsync(CancellationToken ct) => PassAsync(byHand: false, ct);

    /// <summary>The user's or the operator's own pass: as one in auto, whatever the mode.</summary>
    public Task<IReadOnlyList<ContainerStop>> StopDueNowAsync(CancellationToken ct) => PassAsync(byHand: true, ct);

    private Task<IReadOnlyList<ContainerStop>> PassAsync(bool byHand, CancellationToken ct) => _duty.AloneAsync<IReadOnlyList<ContainerStop>>(async () =>
    {
        var done = new List<ContainerStop>();
        _log.Read();
        if (_log.Problem is not null || _duty.HandedOver) return done;
        bool Acts() => (byHand || Mode == HostDutyMode.Auto) && !_duty.HandedOver;

        var found = await FindAsync(ct).ConfigureAwait(false);
        if (found.Reading.Running is null) return done;
        var acted = await SettleAsync(found, Acts, ct).ConfigureAwait(false);
        if (!Acts())
        {
            if (Mode == HostDutyMode.Report && !_duty.HandedOver) await ReportAsync(found, ct).ConfigureAwait(false);
            return done;
        }
        acted |= await StartNeededAsync(found, ct).ConfigureAwait(false);
        if (acted) found = await FindAsync(ct).ConfigureAwait(false);

        // One that would not stop is tried again when the next pass settles what is open, so it can't take the others' turns.
        var tried = new HashSet<string>(StringComparer.Ordinal);
        for (; tried.Count < Limit && Acts(); found = await FindAsync(ct).ConfigureAwait(false))
        {
            if (found.Groups.FirstOrDefault(g => g.Due && !tried.Contains(g.Group.Key)
                && !Stops.Any(s => s.State == ContainerStopState.Planned && s.Group == g.Group.Key)) is not { } due) break;
            tried.Add(due.Group.Key);
            var stop = Record(due, ContainerStopState.Planned);
            await _log.WriteAsync(stop, ct).ConfigureAwait(false);
            if (await StopAsync(stop, ct).ConfigureAwait(false) is { State: ContainerStopState.Stopped } stopped) done.Add(stopped);
        }
        return done;
    }, ct);

    private ContainerStop Record(Judged due, ContainerStopState state)
    {
        var now = _time.GetUtcNow();
        return new ContainerStop(Guid.NewGuid().ToString("N")[..12], due.Group.Key, state, now, now,
            [.. due.Group.Members.Select(m => new StoppedContainer(m.Id, m.Name, m.Restart, m.Pid))],
            Math.Round(due.Idle.TotalMinutes, 1), due.Verdict!.Why);
    }

    /// <summary>Does what is written down. Safe to repeat: what is stopped already stays so.</summary>
    private async Task<ContainerStop> StopAsync(ContainerStop stop, CancellationToken ct)
    {
        string? problem = null;
        foreach (var c in stop.Containers)
        {
            // Else the runtime would start it again by itself.
            if (RestartsByItself.Contains(c.Restart)) problem ??= await _host.SetRestartAsync(c.Id, "no", ct).ConfigureAwait(false);
            if (problem is null) problem = await _host.StopAsync(c.Id, ct).ConfigureAwait(false);
        }
        var now = _time.GetUtcNow();
        stop = problem is null ? stop.To(ContainerStopState.Stopped, now) : stop with { Problem = problem, ChangedAt = now };
        await _log.WriteAsync(stop, ct).ConfigureAwait(false);
        Log(problem is null
            ? $"stopped {stop.Group} ({Names(stop)}): unused for {stop.IdleMinutes:0} minutes; bctl containers start {Name(stop)} starts it again"
            : $"could not stop {stop.Group}: {problem}");
        return stop;
    }

    /// <summary>Starts what was stopped, with the restart policy it had. A container that runs already is left as it is.</summary>
    private async Task<string?> StartAsync(ContainerStop stop, CancellationToken ct)
    {
        string? problem = null;
        foreach (var c in stop.Containers)
        {
            problem ??= await _host.StartAsync(c.Id, ct).ConfigureAwait(false);
            if (RestartsByItself.Contains(c.Restart)) problem ??= await _host.SetRestartAsync(c.Id, c.Restart, ct).ConfigureAwait(false);
        }
        return problem;
    }

    /// <summary>What earlier passes left open: finished, taken back, or closed because somebody else saw to it.</summary>
    /// <returns>Whether a container was stopped or started, so that what was found before no longer holds.</returns>
    private async Task<bool> SettleAsync(Found found, Func<bool> acts, CancellationToken ct)
    {
        var acted = false;
        foreach (var stop in Stops.Where(s => s.Open))
        {
            var presences = new List<ContainerPresence>();
            foreach (var c in stop.Containers) presences.Add(await _host.PresenceAsync(c.Id, ct).ConfigureAwait(false));
            if (presences.Contains(ContainerPresence.Unreadable)) continue;
            var now = _time.GetUtcNow();
            if (presences.Contains(ContainerPresence.Gone)) await CloseAsync(stop.To(ContainerStopState.Gone, now)).ConfigureAwait(false);
            else if (stop.State == ContainerStopState.Stopped)
            {
                if (!presences.Contains(ContainerPresence.Running)) continue;
                // Somebody started it. It gets back what the stop took from it, and no more: the rest is theirs to start.
                string? problem = null;
                foreach (var (c, _) in stop.Containers.Zip(presences).Where(p => p.Second == ContainerPresence.Running && RestartsByItself.Contains(p.First.Restart)))
                    problem ??= await _host.SetRestartAsync(c.Id, c.Restart, ct).ConfigureAwait(false);
                if (problem is null) await CloseAsync(stop.To(ContainerStopState.Started, now)).ConfigureAwait(false);
            }
            else if (presences.TrueForAll(p => p == ContainerPresence.Stopped)) await CloseAsync(stop.To(ContainerStopState.Stopped, now)).ConfigureAwait(false);
            else if (acts())
            {
                var group = found.Groups.FirstOrDefault(g => g.Group.Members.Any(m => stop.Containers.Any(c => c.Id == m.Id)));
                // Still the same containers, and still quiet: finish it. Can't be told yet, or at all: the next pass looks again.
                if (group is null || group.Verdict?.Kind is ContainerVerdictKind.TooEarly or ContainerVerdictKind.Unproven) continue;
                acted = true;
                if (group.Group.Stays is null && group.Verdict?.Kind == ContainerVerdictKind.Quiet) await StopAsync(stop, ct).ConfigureAwait(false);
                else if (await StartAsync(stop, ct).ConfigureAwait(false) is null) await CloseAsync(stop.To(ContainerStopState.TakenBack, now)).ConfigureAwait(false);
            }
        }
        return acted;

        Task CloseAsync(ContainerStop closed)
        {
            Log($"{closed.Group} ({Names(closed)}): {closed.State}");
            return _log.WriteAsync(closed, ct);
        }
    }

    /// <summary>Starts what a live run says it uses and this duty stopped.</summary>
    private async Task<bool> StartNeededAsync(Found found, CancellationToken ct)
    {
        var acted = false;
        foreach (var stop in Stops.Where(s => s.State == ContainerStopState.Stopped))
        {
            var pids = stop.Containers.Select(c => c.Pid).ToList();
            if (found.Runs?.FirstOrDefault(r => stop.Containers.Select(c => c.Name).Append(Name(stop)).Any(n => ContainerRules.Uses(r, n, pids))) is not { } run) continue;
            Log($"starting {stop.Group}: the run {run.Id} uses it");
            await StartRecordedAsync(stop, ct).ConfigureAwait(false);
            acted = true;
        }
        return acted;
    }

    private async Task<string?> StartRecordedAsync(ContainerStop stop, CancellationToken ct)
    {
        if (await StartAsync(stop, ct).ConfigureAwait(false) is { } problem)
        {
            Log($"could not start {stop.Group}: {problem}");
            await _log.WriteAsync(stop with { Problem = problem }, ct).ConfigureAwait(false);
            return problem;
        }
        await _log.WriteAsync(stop.To(ContainerStopState.Started, _time.GetUtcNow()), ct).ConfigureAwait(false);
        Log($"started {stop.Group} ({Names(stop)})");
        return null;
    }

    /// <summary>
    /// Starts what this duty stopped, by its group, project or container name: the way back, and what an agent asks before it
    /// uses it. Returns once it is ready to be used, or says that it isn't yet.
    /// </summary>
    /// <returns>Null for a name this duty stopped nothing of.</returns>
    public async Task<(ContainerStop Stop, bool Ready, string? Problem)?> StartAsync(string name, CancellationToken ct)
    {
        var (stop, problem) = await _duty.AloneAsync<(ContainerStop?, string?)>(async () =>
        {
            _log.Read();
            var last = Stops.LastOrDefault(s => s.Open && (s.Group == name || Name(s) == name || s.Containers.Any(c => c.Name == name)));
            return (last, last is null ? null : _log.Problem ?? await StartRecordedAsync(last, ct).ConfigureAwait(false));
        }, ct).ConfigureAwait(false);
        if (stop is null) return null;
        if (problem is not null) return (stop, false, problem);
        for (var until = _time.GetUtcNow() + ReadyWithin; ; await Task.Delay(TimeSpan.FromMilliseconds(500), _time, ct).ConfigureAwait(false))
        {
            var ready = true;
            foreach (var c in stop.Containers) ready &= await _host.ReadyAsync(c.Id, ct).ConfigureAwait(false) == true;
            if (ready || _time.GetUtcNow() >= until) return (stop, ready, null);
        }
    }

    /// <summary>In report: one line for each time a group became due, which is what auto would have stopped.</summary>
    private async Task ReportAsync(Found found, CancellationToken ct)
    {
        foreach (var due in found.Groups.Where(g => g.Due))
        {
            if (!_reported.Add(due.Group.Key)) continue;
            await _log.WriteAsync(Record(due, ContainerStopState.Reported), ct).ConfigureAwait(false);
            Log($"would stop {due.Group.Key} ({string.Join(", ", due.Group.Members.Select(m => m.Name))}): unused for {due.Idle.TotalMinutes:0} minutes");
        }
        // Used since, or gone: the next time is another.
        _reported.IntersectWith(found.Groups.Where(g => g.Due).Select(g => g.Group.Key));
    }

    private async Task<Found> FindAsync(CancellationToken ct)
    {
        await _looking.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var settings = _settings();
            var reading = await _host.ReadAsync(ct).ConfigureAwait(false);
            // The clocks stay: a runtime that didn't answer once says nothing about the containers.
            if (reading.Running is not { } running) return new Found(_time.GetUtcNow(), reading, [], null);
            var groups = ContainerRules.Groups(running, settings);
            var runs = LiveRuns is null ? [] : running.Count == 0 && !Stops.Any(s => s.Open) ? [] : await LiveRuns(ct).ConfigureAwait(false);
            var clients = groups.Any(g => g.Stays is null) ? _host.Clients() : [];
            var around = new ContainerSurroundings(_time.GetUtcNow(), runs, clients, _host.Use);
            var judged = groups.Select(g => g.Stays is null ? Judge(g, around, settings) : new Judged(g, null, TimeSpan.Zero, false)).ToList();
            foreach (var gone in _clocks.Keys.Except(judged.Where(j => j.Verdict is not null).Select(j => j.Group.Key)).ToList()) _clocks.Remove(gone);
            return new Found(around.At, reading, judged, runs);
        }
        finally { _looking.Release(); }
    }

    // Under _looking.
    private Judged Judge(ContainerGroup group, ContainerSurroundings around, ContainerSettings settings)
    {
        var known = _clocks.TryGetValue(group.Key, out var clock);
        clock ??= new Clock(around.At);
        // Two looks close together are both held against the reading before them.
        var fresh = clock.Last is { } last && around.At - last.At >= ContainerRules.ShortestCpuSpan;
        var before = fresh || clock.Before is null ? clock.Last : clock.Before;
        var verdict = ContainerRules.Judge(group, around, settings.IdleFor, before, out var cpu);
        if (cpu is { } seconds && (fresh || clock.Last is null)) clock = clock with { Before = clock.Last, Last = (seconds, around.At) };
        if (verdict.Kind is ContainerVerdictKind.Used or ContainerVerdictKind.Unproven || !known) clock = clock with { UsedAt = around.At };
        _clocks[group.Key] = clock;
        var idle = around.At - clock.UsedAt;
        return new Judged(group, verdict, idle, verdict.Kind == ContainerVerdictKind.Quiet && idle >= settings.IdleFor);
    }

    private static string Name(ContainerStop stop) => stop.Group[(stop.Group.IndexOf(':') + 1)..];
    private static string Names(ContainerStop stop) => string.Join(", ", stop.Containers.Select(c => c.Name));
    private static void Log(string text) => ServerLog.Log($"containers: {text}", "containers");

    public void Dispose() => _duty.Dispose();
}
