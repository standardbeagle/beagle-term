using System.Globalization;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/overuse.kdl against the daemon's over-use check (FleetOveruse) on a test clock, its machine a fake
/// tman: runner-a (12 cores, 32 GB) with one run r1 in its default queue, booked 2 cores and 2 GB, whose
/// process tree burns the cores and holds the memory the driver sets. Polls are every 15 s of test time and
/// the check ticks after each, as the daemon does after every poll. The agent is an idle terminal of this
/// daemon, so a note lands typed; it started r1 through an operation (op start), which r1's btproc label names
/// (fleet-run stamps it) and which reads no notes.
///
/// Bindings (docs/features/fleet-allocation.md, "Over-use"):
///   detect*            (environment) r1 runs at 7 cores (threshold 4), polled until the incident starts (60 s across 2+
///                      polls) — Slowed: on a machine tman has reported pressure on for over two minutes; Severe: and 9 GB
///                      with 31 of the machine's 32 GB in use; NoAgent: no btproc label and no provenance
///   reply*             fleet.overuseReply {incident, action} from the agent's terminal (its token; as stranger, another terminal's), through
///                      FleetRpcHandler, then one poll; with no incident yet, an id nothing issued
///   userLetsFinish     the window's answer "leave" to the posted question (the surfaces' daemon-question
///   userKills          callback, FleetOveruse.TryAnswer); "cancel" — the fake tman takes the kill and drops
///                      r1 from its next listing (no reply polls after it). With no open question, the last one asked (or none)
///   fiveMinutes (clock) 20 polls 15 s apart, r1 still over
///   slowsMachine       tman reports pressure; polled until two minutes of it have passed
///   workWaits          w1 waits for 12 cores with 10 free; polled for five minutes and a quarter
///   conditionEnds      pressure, w1 and the memory are gone, r1 still at 7 cores; one poll
///   runsOutOfMemory    r1's memory grows to 9 GB and the machine's use to 31 GB; polled for a minute and a quarter
///   excessEnds         r1 drops to 1 core and 1 GB; polled until the incident ends (2 readings under)
/// Observed: the run's overuse mark in the snapshot (FleetOveruse.Annotate, which is what marks the runs of
/// fleet.allocation), the notes and open questions, and the fleet.overuse event "ended" once the mark is gone.
/// </summary>
sealed class OveruseDriver : IScenarioDriver
{
    public const string Fixture = "runner-a-one-run";
    private const string Machine = "runner-a";
    private const string RunId = "r1";
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(15);
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-16T10:00:00Z", CultureInfo.InvariantCulture);

    private readonly FakeTimeProvider _time = new(T0);
    private readonly FleetOveruse _check;
    private readonly FleetAllocations _alloc;
    private readonly FleetRpcHandler _handler;
    private readonly Peer _agentPeer = new();
    private readonly string _agentPid = "sw-agent-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _agentToken;
    // What the agent started the run with (op start): the run's btproc names it, and the daemon knows who started it.
    private readonly string _opPid = "sw-op-" + Guid.NewGuid().ToString("N")[..8];
    private readonly Peer _otherPeer = new();
    private readonly string _otherPid = "sw-other-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _otherToken;
    private string _answeredBy = "";               // the role whose answer was let through last
    private DateTimeOffset _polled = T0;

    // The fake tman's one run, as its last poll listed it (the snapshot changes only when tman is polled).
    private bool _listed = true;
    private bool _killTaken;
    private bool _withAgent = true;
    private double _coresNow = 1;
    private double _cpu;
    private long _memNow = 1024;
    private bool _slowed;
    private bool _waiter;
    private long _inUse = 8192;

    // What the check did through its host.
    private readonly List<OveruseQuestion> _asked = [];
    private readonly HashSet<string> _open = [];   // the questions the user can see
    private int _notes;                            // the notes the agent got
    private readonly List<string> _events = [];

    public OveruseDriver()
    {
        _agentToken = ProcessTokens.Issue(_agentPid);
        _otherToken = ProcessTokens.Issue(_otherPid);
        _check = new FleetOveruse(new Host(this), _time, startTimer: false);
        _alloc = new FleetAllocations(aggregates: true, inventoryPath: null, transportOf: s => new NoTransport(s.Name), time: _time,
            startPolling: false, localName: "statewalk-hub");
        _alloc.UseOveruse(_check);
        _handler = new FleetRpcHandler(null, null, new DesktopChangeFeed(), pid => pid == _agentPid || pid == _otherPid, pid => "agent terminal", _time, _alloc)
        {
            StartersOf = pid => pid == _opPid ? [_agentPid] : [],
        };
    }

    public void Dispose()
    {
        _handler.Dispose();
        _check.Dispose();
        ProcessTokens.Revoke(_agentPid);
        ProcessTokens.Revoke(_otherPid);
    }

    // ---- the fake tman and the poll ---------------------------------------------------------------

    private FleetSnapshotWire Snapshot()
    {
        var at = _polled.ToUnixTimeMilliseconds();
        var machine = new FleetMachineWire(Machine, "runner", "ssh", "ok", null, at, Machine, "linux", "native", null, null,
            new FleetCostWire(12, 32768), null,
            [new FleetQueueWire("default", new FleetCostWire(12, 32768), new FleetCostWire(2, 2048), new FleetCostWire(10, 30720),
                new FleetCostWire(0, 0), false, _listed ? 1 : 0, 0, new FleetQueueMeasuredWire("on", null, 10, 24576, _inUse))], null,
            Pressure: new TmanPressure(_slowed, _slowed));
        var labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["kind"] = "build" };
        if (_withAgent) labels["btproc"] = _opPid;
        var runs = _listed
            ? new List<FleetAllocationWire>
            {
                new(RunId, Machine, "default", "build", "running", "dotnet-test", "dotnet", labels, null, null, null, null,
                    2, 2048, null, null, null, null, null, null, false, false, false, "tman", TmanId: RunId,
                    CurrentCores: _coresNow, CpuSeconds: _cpu, Pid: 4242, CurrentMemMb: _memNow),
            }
            : [];
        // 12 cores wanted, 10 free: it would fit if r1 gave back the 5 it uses past its booking.
        if (_waiter)
            runs.Add(new("w1", Machine, "default", "test", "waiting", "other", "dotnet", [], null, null, null, null,
                12, 1024, null, null, null, null, null, 1, false, false, false, "tman", TmanId: "w1"));
        var agents = new List<FleetAgentWire>();
        return new FleetSnapshotWire(1, at, "statewalk", [], [machine], runs, agents);
    }

    private async Task PollForAsync(TimeSpan span)
    {
        for (var t = TimeSpan.Zero; t < span; t += Poll) await PollAsync();
    }

    /// <summary>tman is polled 15 s later (the run burns its cores meanwhile), then the check ticks.</summary>
    private async Task PollAsync()
    {
        _time.Advance(Poll);
        _polled = _time.GetUtcNow();
        if (_killTaken) _listed = false;
        _cpu += _coresNow * Poll.TotalSeconds;
        await _check.TickAsync(CancellationToken.None);
    }

    private FleetOveruse.Episode? Open => _check.Episodes.FirstOrDefault(e => e.RunId == RunId);

    private async Task<bool> PollUntilAsync(Func<bool> done, int most)
    {
        for (var i = 0; i < most && !done(); i++) await PollAsync();
        return done();
    }

    // ---- perform ------------------------------------------------------------------------------------

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "detect" or "detectNoAgent" or "detectSlowed" or "detectNoAgentSlowed" or "detectSevere":
            {
                _withAgent = !r.Action.StartsWith("detectNoAgent", StringComparison.Ordinal);
                if (r.Action.EndsWith("Slowed", StringComparison.Ordinal))
                {
                    _slowed = true;
                    await PollForAsync(OveruseRule.SlowedFor + Poll);
                }
                if (r.Action == "detectSevere") (_memNow, _inUse) = (9216, 31744);
                _coresNow = 7;
                return await PollUntilAsync(() => Open is not null, 20)
                    ? Reply.Done() : Reply.Fault("no incident started within 20 polls of r1 at 7 cores");
            }
            case var a when a!.StartsWith("reply", StringComparison.Ordinal):
            {
                var action = a switch
                {
                    "replyFinishing" => "finishing",
                    "replyFixedFuture" => "fixed-future",
                    "replyRestarting" => "restarting",
                    "replyKilled" => "killed",
                    "replyNeedsUser" => "needs-user",
                    _ => throw new InvalidOperationException(a),
                };
                var incident = Open?.Incident ?? _lastIncident ?? "ov-000000000000";
                var stranger = r.Role == "stranger";
                var frame = await Rpc.CallAsync(_handler, stranger ? _otherPeer : _agentPeer, "fleet.overuseReply",
                    new JsonObject { ["incident"] = incident, ["action"] = action, ["callerToken"] = stranger ? _otherToken : _agentToken });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                _answeredBy = stranger ? "stranger" : "agent";
                // The next poll, so needs-user is acted on; a run tman is killing would be gone from it, and while the machine
                // is running out of memory the minute before the user is asked is runsOutOfMemory's and fiveMinutes' to pass.
                if (!_killTaken && (action == "needs-user" || _inUse < 31744)) await PollAsync();
                return Reply.Done();
            }
            case "userLetsFinish" or "userKills":
            {
                var q = _asked.LastOrDefault();
                var answered = q is not null && _check.TryAnswer(q.OwnerProcessId, q.Id, r.Action == "userKills" ? FleetOveruse.CancelChoice : FleetOveruse.LeaveChoice);
                if (answered) _open.Remove(q!.Id);
                return answered ? Reply.Done() : Reply.Refused("no-question", q is null ? "nothing was asked" : "the question is not open");
            }
            case "fiveMinutes":
                for (var i = 0; i < 20; i++) await PollAsync();
                return Reply.Done();
            case "slowsMachine":
                _slowed = true;
                await PollForAsync(OveruseRule.SlowedFor + Poll);
                return Reply.Done();
            case "workWaits":
                _waiter = true;
                await PollForAsync(OveruseRule.WaitLimit + Poll);
                return Reply.Done();
            case "conditionEnds":
                (_memNow, _inUse, _slowed, _waiter) = (1024, 8192, false, false);
                await PollAsync();
                return Reply.Done();
            case "runsOutOfMemory":
                (_memNow, _inUse) = (9216, 31744);
                await PollForAsync(FleetOveruse.SevereEscalateAfter + Poll * 2);
                return Reply.Done();
            case "excessEnds":
                _coresNow = 1;
                (_memNow, _inUse, _slowed, _waiter) = (1024, 8192, false, false);
                return await PollUntilAsync(() => Open is null, 10)
                    ? Reply.Done() : Reply.Fault("the incident did not end within 10 polls of r1 at 1 core");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private string? _lastIncident;

    // ---- observe ------------------------------------------------------------------------------------

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var mark = _check.Annotate(Snapshot()).Allocations.FirstOrDefault(a => a.Id == RunId)?.Overuse;
        if (mark is null)
        {
            if (_lastIncident is { } done && _events.Contains("ended:" + done)) return Task.FromResult(Reply.Ok(_withAgent ? "Ended" : "EndedNoAgent"));
            return Task.FromResult(Reply.Ok(_lastIncident is null ? "None" : "Gone(no ended event)"));
        }
        _lastIncident = mark.Incident;
        var handled = mark.Reply is not null and not "killed";
        var harm = mark.Need switch { null => "Quiet", "oom-risk" => "Severe", _ => "" };
        var state = mark.Stage switch
        {
            "told" when _notes > 0 => "Told" + harm,
            "replied" => (handled ? "Replied" : "Killed") + harm,
            "watching" when mark.Need is null && (_notes == 0 || mark.Owner is null) => mark.Owner is null ? "WatchedNoAgent" : "Watched",
            "asked" when mark.Escalated == "needs-user" => "AskedForUser",
            "asked" when mark.Reply is not null => handled ? "AskedInHand" : "AskedKilled",
            "asked" when mark.Owner is null => "AskedNoAgent",
            "asked" when _notes > 0 => "AskedUnanswered",
            "left" => mark.Owner is null ? "LeftNoAgent" : "Left",
            "cancelling" => mark.Owner is null ? "CancellingNoAgent" : "Cancelling",
            var s => $"Other({s}, need {mark.Need ?? "none"}, {_notes} note(s))",
        };
        if (_open.Count != (mark.Stage == "asked" ? 1 : 0)) state = $"{state}({_open.Count} question(s) up)";
        return Task.FromResult(Reply.Ok(state, new()
        {
            ["need"] = mark.Need ?? "",
            ["escalated"] = mark.Escalated ?? "",
            ["reply"] = mark.Reply ?? "",
            ["answeredBy"] = _answeredBy,
        }));
    }

    // ---- the daemon's side, faked -------------------------------------------------------------------

    private sealed class NoTransport(string machine) : ITmanTransport
    {
        public string Machine { get; } = machine;
        public bool ViaSsh => false;
        public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs) => ("false", tmanArgs);
    }

    private sealed class Host(OveruseDriver d) : IFleetOveruseHost
    {
        public FleetSnapshotWire Snapshot() => d.Snapshot();
        public string? ActivityOf(string processId) => processId == d._agentPid || processId == d._opPid ? ActivityClassifier.Idle : null;
        public string AgentOver(string processId) => processId == d._opPid ? d._agentPid : processId;
        public Task<bool> SendAsync(string processId, string text, bool typed, CancellationToken ct)
        {
            if (processId != d._agentPid) return Task.FromResult(false);
            d._notes++;
            return Task.FromResult(true);
        }
        public bool Ask(OveruseQuestion question) { d._asked.Add(question); d._open.Add(question.Id); return true; }
        public void Withdraw(string ownerProcessId, string questionId) => d._open.Remove(questionId);
        public Task<bool> CancelRunAsync(string machine, string runId, CancellationToken ct)
        {
            d._killTaken = true; // tman took the kill: the run is gone from its next listing
            return Task.FromResult(true);
        }
        public void Wake(string machine) { }
        public string Owner => "statewalk";
        public void Emit(string type, string? processId, object data)
        {
            var p = data.GetType().GetProperty("state")?.GetValue(data) as string;
            var inc = data.GetType().GetProperty("incident")?.GetValue(data) as string;
            if (p is not null && inc is not null)
            {
                d._events.Add(p + ":" + inc);
                d._lastIncident ??= inc;
            }
        }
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
