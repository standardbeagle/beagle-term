using System.Globalization;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/overuse-escalation-race.kdl over the same fake tman as <see cref="OveruseDriver"/>: runner-a's run r1, booked
/// 2 cores, burns 7, and its btproc label names an idle agent terminal of this daemon, which the fixture lets the check
/// tell (polls until the note is typed). From then on every poll's tick runs as actor tick on its own task, so it can
/// park at <c>fleet.overuse.escalating</c> (decided and marked) and <c>fleet.overuse.asked</c> (question up).
///
/// Bindings: escalate = poll every 15 s of test time until the tick parks deciding (at most 25 polls); standDown =
/// 25 polls in which it never does; post/finish = let it go to its next point / its end; replyFirst/replyLate =
/// fleet.overuseReply {incident, action: finishing} from the agent's terminal; userKills = the window's Kill on the
/// question the check posted (FleetOveruse.TryAnswer). Observed: where the tick is parked, the reply's answer (its
/// stage), and the question and whether the Kill was taken.
/// </summary>
sealed class EscalationDriver : IScenarioDriver
{
    public const string Fixture = "runner-a-agent-told";
    private const string Machine = "runner-a";
    private const string RunId = "r1";
    private const string TickActor = "tick";
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(15);

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-17T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly SeamControl _seams = new();
    private readonly FleetOveruse _check;
    private readonly FleetAllocations _alloc;
    private readonly FleetRpcHandler _handler;
    private readonly Peer _agentPeer = new();
    private readonly string _agentPid = "sw-agent-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _agentToken;
    private DateTimeOffset _polled;
    private double _cpu;
    private readonly List<OveruseQuestion> _asked = [];
    private Task? _tick;
    private bool _quiet;
    private string? _replyStage;
    private bool? _killTaken;

    public EscalationDriver()
    {
        _polled = _time.GetUtcNow();
        _agentToken = ProcessTokens.Issue(_agentPid);
        _check = new FleetOveruse(new Host(this), _time, startTimer: false);
        _alloc = new FleetAllocations(aggregates: true, inventoryPath: null, transportOf: s => new NoTransport(s.Name), time: _time,
            startPolling: false, localName: "statewalk-hub");
        _alloc.UseOveruse(_check);
        _handler = new FleetRpcHandler(null, null, new DesktopChangeFeed(), pid => pid == _agentPid, pid => "agent terminal", _time, _alloc);
        _seams.Arm(TickActor, "fleet.overuse.escalating", "fleet.overuse.asked");
    }

    public async Task<Reply?> StartAsync()
    {
        for (var i = 0; i < 20 && !(Open?.Told ?? false); i++) await PollAsync();
        return Open is { Told: true } ? null : Reply.Fault("the agent was not told within 20 polls of r1 at 7 cores");
    }

    public void Dispose()
    {
        _seams.Dispose();
        _handler.Dispose();
        _check.Dispose();
        ProcessTokens.Revoke(_agentPid);
    }

    private FleetOveruse.Episode? Open => _check.Episodes.FirstOrDefault(e => e.RunId == RunId);

    private Task PollAsync()
    {
        _time.Advance(Poll);
        _polled = _time.GetUtcNow();
        _cpu += 7 * Poll.TotalSeconds;
        return _check.TickAsync(CancellationToken.None);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "escalate" or "standDown":
                for (var i = 0; i < 25; i++)
                {
                    _tick = SeamControl.Start(TickActor, PollAsync);
                    if (await _seams.SettleAsync(TickActor, _tick) is not null) return Reply.Done();
                    try { await _tick.WaitAsync(TimeSpan.FromSeconds(20)); }
                    catch (TimeoutException) { return Reply.Fault("a tick neither parked nor ended"); }
                }
                _quiet = r.Action == "standDown";
                return Reply.Done();
            case "post" or "finish":
                if (_tick is null || !_seams.Go(TickActor)) return Reply.Fault("the tick was not parked");
                await _seams.SettleAsync(TickActor, _tick);
                if (r.Action == "finish")
                {
                    try { await _tick.WaitAsync(TimeSpan.FromSeconds(20)); }
                    catch (TimeoutException) { return Reply.Fault("the tick did not finish"); }
                }
                return Reply.Done();
            case "replyFirst" or "replyLate":
            {
                var frame = await Rpc.CallAsync(_handler, _agentPeer, "fleet.overuseReply",
                    new JsonObject { ["incident"] = Open?.Incident ?? "ov-000000000000", ["action"] = "finishing", ["callerToken"] = _agentToken });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                _replyStage = frame.GetProperty("result").GetProperty("stage").GetString();
                return Reply.Done();
            }
            case "userKills":
            {
                if (_asked.LastOrDefault() is not { } q) return Reply.Fault("nothing was asked");
                _killTaken = _check.TryAnswer(q.OwnerProcessId, q.Id, FleetOveruse.CancelChoice);
                return Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Tick" => Reply.Ok(_seams.ParkedAt(TickActor) switch
        {
            "fleet.overuse.escalating" => "Marked",
            "fleet.overuse.asked" => "Posted",
            _ when _quiet && _asked.Count == 0 => "Quiet",
            _ when _asked.Count > 0 && _tick is { IsCompleted: true } => "Done",
            _ when _asked.Count == 0 => "Before",
            _ => "Running",
        }),
        "Reply" => Reply.Ok(_replyStage switch
        {
            null => "None",
            "replied" => "Replied",
            "asked" or "cancelling" or "left" => "Late",   // the user has it: asked, or already decided
            var s => $"Answered({s})",
        }),
        "Question" => Reply.Ok(_asked.Count == 0 ? "None"
            : _killTaken switch { true => "Killed", false => "Refused", null => "Answerable" }),
        _ => Reply.Fault($"no machine {machine}"),
    });

    // ---- the fake tman: one run over its booking ------------------------------------------------------

    private FleetSnapshotWire Snapshot()
    {
        var at = _polled.ToUnixTimeMilliseconds();
        var machine = new FleetMachineWire(Machine, "runner", "ssh", "ok", null, at, Machine, "linux", "native", null, null,
            new FleetCostWire(12, 32768), null,
            [new FleetQueueWire("default", new FleetCostWire(12, 32768), new FleetCostWire(2, 2048), new FleetCostWire(10, 30720),
                new FleetCostWire(0, 0), false, 1, 0)], null,
            Pressure: new TmanPressure(Memory: false, Cpu: true)); // slowed throughout: somebody has to step in
        var labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["kind"] = "build", ["btproc"] = _agentPid };
        var runs = new List<FleetAllocationWire>
        {
            new(RunId, Machine, "default", "build", "running", "dotnet-test", "dotnet", labels, null, null, null, null,
                2, 2048, null, null, null, null, null, null, false, false, false, "tman", TmanId: RunId,
                CurrentCores: 7, CpuSeconds: _cpu, Pid: 4242, CurrentMemMb: 1024),
        };
        return new FleetSnapshotWire(1, at, "statewalk", [], [machine], runs, []);
    }

    private sealed class NoTransport(string machine) : ITmanTransport
    {
        public string Machine { get; } = machine;
        public bool ViaSsh => false;
        public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs) => ("false", tmanArgs);
    }

    private sealed class Host(EscalationDriver d) : IFleetOveruseHost
    {
        public FleetSnapshotWire Snapshot() => d.Snapshot();
        public string? ActivityOf(string processId) => processId == d._agentPid ? ActivityClassifier.Idle : null;
        public Task<bool> SendAsync(string processId, string text, bool typed, CancellationToken ct) => Task.FromResult(processId == d._agentPid);
        public bool Ask(OveruseQuestion question) { d._asked.Add(question); return true; }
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
