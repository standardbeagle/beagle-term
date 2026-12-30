using System.Globalization;
using BeagleTerm.SessionServer.Containers;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/container-idle-stop.kdl over the daemon's duty (ContainerIdleStop) with its record on disk, on a test clock and a
/// container runtime in memory.
///
/// Bindings: time = passes, one every two minutes of test time; serverEndsInTheStop = passes until the runtime's stop throws,
/// then a new duty on the same record; the other environment actions change what the runtime or the host shows; start =
/// ContainerIdleStop.StartAsync by the container's name.
/// Observed: the container itself, and whether the record holds a stop that is only planned.
/// </summary>
sealed class ContainerIdleStopDriver(string directory) : IScenarioDriver, IContainerHost
{
    public const string Fixture = "one-container-nobody-connects-to";
    private const string Name = "db";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-30T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly ContainerSettings _settings = new() { Entries = [new(ContainerEntryKind.Container, Name, [])] };
    private ContainerIdleStop _duty = null!;
    private DateTimeOffset _startedAt;
    private bool _running = true, _connected, _run, _untold, _endsInStop;
    private string _restart = "always";

    public Task<Reply?> StartAsync()
    {
        _startedAt = _time.GetUtcNow().AddDays(-1);
        _duty = Server();
        return Task.FromResult<Reply?>(null);
    }

    public void Dispose()
    {
        _duty?.Dispose();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private ContainerIdleStop Server() => new(this, () => _settings, Path.Combine(directory, "container-stop.json"),
        Path.Combine(directory, "container-stops.json"), _time, envMode: "auto")
    {
        LiveRuns = _ => Task.FromResult<IReadOnlyList<LiveRun>?>(_run ? [new("run1", new Dictionary<string, string> { ["container"] = Name })] : []),
    };

    private async Task<Reply> PassesAsync(int minutes)
    {
        for (var m = 0; m < minutes; m += 2)
        {
            await _duty.PassAsync(CancellationToken.None);
            _time.Advance(ContainerIdleStop.Interval);
        }
        return Reply.Done();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "idleTimePasses": return await PassesAsync(66);
            case "timePassesInUse" or "timePassesUntold": return await PassesAsync(34);
            case "nextPassFinishes" or "nextPassTakesBack": return await PassesAsync(4);
            case "serverEndsInTheStop":
                _endsInStop = true;
                try { await PassesAsync(66); }
                catch (IOException) { _endsInStop = false; }
                if (_endsInStop) return Reply.Fault("no stop was begun");
                _duty.Dispose();
                _duty = Server();
                return Reply.Done();
            case "connects":
                _connected = true;
                return Reply.Done();
            case "useEnds":
                (_connected, _run) = (false, false);
                return Reply.Done();
            case "cannotBeRead":
                _untold = true;
                return Reply.Done();
            case "canBeReadAgain":
                _untold = false;
                return Reply.Done();
            case "runNeedsIt":
                _run = true;
                return await PassesAsync(2);
            case "somebodyStartsIt":
                Runs();
                return await PassesAsync(2);
            case "start":
                return await _duty.StartAsync(Name, CancellationToken.None) switch
                {
                    null => Reply.Refused("not-found", "this server stopped nothing of that name"),
                    { Problem: { } problem } => Reply.Fault(problem),
                    { Ready: false } => Reply.Fault("it is not ready"),
                    _ => Reply.Done(),
                };
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var use = _untold ? "unknown" : _connected || _run ? "some" : "none";
        var planned = _duty.Stops.Any(s => s.State == ContainerStopState.Planned);
        var recorded = _duty.Stops.Any(s => s.State == ContainerStopState.Stopped);
        var state = (_running, planned, recorded) switch
        {
            (false, false, true) => "Stopped",
            (true, var cutOff, false) => (cutOff ? "CutOff" : "") + use switch { "some" => "Used", "unknown" => "Untold", _ => cutOff ? "" : "Idle" },
            _ => $"running {_running}, planned {planned}, recorded {recorded}",
        };
        return Task.FromResult(Reply.Ok(state, new() { ["running"] = _running ? "yes" : "no", ["use"] = use, ["restart"] = _restart }));
    }

    private void Runs()
    {
        if (!_running) _startedAt = _time.GetUtcNow();
        _running = true;
    }

    public Task<ContainerReading> ReadAsync(CancellationToken ct) => Task.FromResult(new ContainerReading(true,
        _running ? [new ContainerFacts("id-db", Name, 42, _startedAt, new Dictionary<string, string>(), _restart, false, false, [])] : []));
    public ContainerUse Use(ContainerFacts container) => new(_untold ? null : _connected ? 1 : 0, 10);
    public IReadOnlyList<ContainerClient>? Clients() => [];
    public Task<ContainerPresence> PresenceAsync(string id, CancellationToken ct) => Task.FromResult(_running ? ContainerPresence.Running : ContainerPresence.Stopped);
    public Task<bool?> ReadyAsync(string id, CancellationToken ct) => Task.FromResult<bool?>(_running ? true : null);

    public Task<string?> SetRestartAsync(string id, string policy, CancellationToken ct)
    {
        _restart = policy;
        return Task.FromResult<string?>(null);
    }

    public Task<string?> StopAsync(string id, CancellationToken ct)
    {
        if (_endsInStop) throw new IOException("the server ended");
        _running = false;
        return Task.FromResult<string?>(null);
    }

    public Task<string?> StartAsync(string id, CancellationToken ct)
    {
        Runs();
        return Task.FromResult<string?>(null);
    }
}
