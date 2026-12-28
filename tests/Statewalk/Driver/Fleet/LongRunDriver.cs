using System.Globalization;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/long-run-note.kdl: the real over-use check over a fake tman whose machine runner-a runs r1, inside its booking of
/// 4 cores, with a history of five runs of five minutes. Its btproc label names an idle terminal of this daemon, and the
/// notes typed into that terminal are counted.
///
/// Bindings: the run's age, a run waiting behind it for ten minutes, and whether runner-a answers are the fake's; after each
/// step the check sees six polls, two minutes apart on the test clock. Observed: the fake's own state, and the count of notes.
/// </summary>
sealed class LongRunDriver : IScenarioDriver
{
    public const string Fixture = "runner-a-long-run";
    private const string Machine = "runner-a";
    private const string Agent = "sw-long-run-agent";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-24T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly FleetOveruse _check;
    private string _run = "InTime";
    private bool _waits, _answers = true;
    private int _told;

    public LongRunDriver() => _check = new FleetOveruse(new Host(this), _time, startTimer: false);

    public async Task<Reply?> StartAsync()
    {
        await PollsAsync();
        return null;
    }

    public void Dispose() => _check.Dispose();

    private async Task PollsAsync()
    {
        for (var i = 0; i < 6; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(2));
            await _check.TickAsync(CancellationToken.None);
        }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "takesLong" or "takesLongWhileWaited": _run = "Long"; break;
            case "ends": _run = "Ended"; break;
            case "comesEarly" or "comesLate" or "comesAgain": _waits = true; break;
            case "goesElsewhere": _waits = false; break;
            case "goesSilent": _answers = false; break;
            case "comesBack": _answers = true; break;
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        await PollsAsync();
        return Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Run" => Reply.Ok(_run),
        "Waiter" => Reply.Ok(_waits ? "KeptOut" : "None"),
        "Machine" => Reply.Ok(_answers ? "Answers" : "Silent"),
        "Note" => Reply.Ok(_told switch { 0 => "None", 1 => "Told", _ => "Twice" }),
        _ => Reply.Fault($"no machine {machine}"),
    });

    private FleetSnapshotWire Snapshot()
    {
        var now = _time.GetUtcNow();
        long Ago(double minutes) => now.AddMinutes(-minutes).ToUnixTimeMilliseconds();
        var runs = new List<FleetAllocationWire>();
        if (_answers && _run != "Ended")
            runs.Add(new("r1", Machine, "default", "test", "running", "suite", "dotnet", new Dictionary<string, string>(StringComparer.Ordinal) { ["btproc"] = Agent },
                null, null, null, null, 4, 2048, null, null, null, null, Ago(_run == "Long" ? 16 : 4), null, false, false, false, "tman", TmanId: "r1",
                CurrentCores: 1, Pid: 4242, CurrentMemMb: 1024, PredictedWallSeconds: 300, PredictedRuns: 5));
        if (_answers && _waits)
            runs.Add(new("w1", Machine, "default", "test", "waiting", "other", "dotnet", new Dictionary<string, string>(StringComparer.Ordinal),
                null, null, null, null, 3, 1024, null, null, null, Ago(10), null, 1, false, false, false, "tman", TmanId: "w1"));
        var machine = new FleetMachineWire(Machine, "runner", "ssh", _answers ? "ok" : "unreachable", null, now.ToUnixTimeMilliseconds(), Machine, "linux", "native",
            null, null, new FleetCostWire(6, 32768), null,
            _answers ? [new FleetQueueWire("default", new FleetCostWire(6, 32768), new FleetCostWire(4, 2048), new FleetCostWire(2, 30720), new FleetCostWire(0, 0),
                false, 1, _waits ? 1 : 0)] : [], null);
        return new FleetSnapshotWire(1, now.ToUnixTimeMilliseconds(), "statewalk", [], [machine], runs, []);
    }

    private sealed class Host(LongRunDriver d) : IFleetOveruseHost
    {
        public FleetSnapshotWire Snapshot() => d.Snapshot();
        public string? ActivityOf(string processId) => processId == Agent ? ActivityClassifier.Idle : null;
        public Task<bool> SendAsync(string processId, string text, bool typed, CancellationToken ct) { d._told++; return Task.FromResult(true); }
        public bool Ask(OveruseQuestion question) => true;
        public void Withdraw(string ownerProcessId, string questionId) { }
        public Task<bool> CancelRunAsync(string machine, string runId, CancellationToken ct) => Task.FromResult(true);
        public void Wake(string machine) { }
        public string Owner => "statewalk";
        public void Emit(string type, string? processId, object data) { }
        public Task<OveruseTrace?> TraceAsync(string machine, string runId, CancellationToken ct) => Task.FromResult<OveruseTrace?>(null);
        public Task<bool?> SendRemoteAsync(string hostKey, string processId, string text, CancellationToken ct) => Task.FromResult<bool?>(false);
        public Task<string?> RaiseBookingAsync(string machine, string? queue, int pid, double cores, long memMb, string incident, CancellationToken ct) =>
            Task.FromResult<string?>(null);
        public Task<bool> ReleaseBookingAsync(string machine, string holdId, CancellationToken ct) => Task.FromResult(true);
        public Task<(string Root, IReadOnlyList<string> Findings)?> ScanCapsAsync(string machine, string runId, CancellationToken ct) =>
            Task.FromResult<(string Root, IReadOnlyList<string> Findings)?>(null);
        public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>?> AncestorsAsync(string machine, IReadOnlyList<int> pids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<int>>?>(new Dictionary<int, IReadOnlyList<int>>());
    }
}
