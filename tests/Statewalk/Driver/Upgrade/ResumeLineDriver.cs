using BeagleTerm.Agents;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Shutdown;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/resume-line-handover.kdl against the real ledger and its file. The daemon's part is played as ProcessRpcHandler,
/// ShutdownPlanner and the live upgrade play it: the line is looked at after every step while it waits, a stop records what
/// runs, and the successor and the server that starts afterwards are ledgers of their own over the same file.
/// </summary>
sealed class ResumeLineDriver : IScenarioDriver
{
    public const string Fixture = "a-shell-holding-a-line";

    private const string Lost = "lost", Stays = "stays";
    private static readonly string[] Argv = ["claude", "--resume", "s-1"];
    private static readonly HashSet<string> Moving = ["moves"];

    private readonly string _root;
    private readonly ShutdownLedger _ledger;
    private readonly LedgerDecision _decision;
    private readonly HeldShellResume _held;
    private string _line = "Waiting", _stop = "None", _handover = "NotYet", _next = "Nothing";

    public ResumeLineDriver(string root)
    {
        Directory.CreateDirectory(_root = root);
        Of("older").Record(ShutdownPlanner.ActionStop, [Shell(Lost)]);
        _ledger = Of("this");
        _decision = _ledger.Take(Lost, heldBy: Stays) ?? throw new InvalidOperationException("the lost terminal's record was not there");
        _held = new HeldShellResume(_decision, Argv);
    }

    private ShutdownLedger Of(string instanceId) => new(Path.Combine(_root, ShutdownLedger.FileName), instanceId);

    /// <summary>What the daemon would record of a terminal now: the agent and its line, until the line is given up.</summary>
    private LedgerTerminal Shell(string id) => _line == "Back"
        ? new(id, ActivityClassifier.Idle, null, "bash")
        : new(id, _line == "Typed" ? ActivityClassifier.Working : ActivityClassifier.Idle, "claude", "bash") { ShellResume = Argv };

    public Task<Reply?> StartAsync() => Task.FromResult<Reply?>(null);

    public void Dispose() { }

    public Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "giveBack":
                _ledger.PutBack(_decision, Argv, Stays, byHand: false);
                _line = "Back";
                break;
            case "type":
                _ledger.Typing(Stays, Argv, byHand: true);
                _ledger.Typing(Stays, Argv, byHand: false);
                _ledger.Release(Stays);
                _line = "Typed";
                break;
            case "announce":
                _ledger.Record(ShutdownPlanner.ActionStop, [Shell(Stays)]);
                _stop = "Announced";
                break;
            case "settle":
                _ledger.Record(ShutdownPlanner.ActionStop, [Shell(Stays)]);
                _ledger.Settle([Stays]);
                _stop = "Final";
                break;
            case "cancel":
                _ledger.ForgetOwn();
                _stop = "None";
                break;
            case "handOver":
                _ledger.HandOver(ShutdownPlanner.ActionReplace, [Shell(Stays)], Moving);
                _handover = "UnderWay";
                break;
            case "take":
                if (Of("next").Take(Stays) is null) return Task.FromResult(Reply.Refused("no-record", "the terminal is not on record as cut off"));
                _next = "Took";
                break;
            case "fails" or "failsTyped":
                _ledger.HandoverFailed();
                _handover = "Failed";
                break;
            case "succeeds":
                _ledger.HandedOn();
                _handover = "Succeeded";
                break;
            default: return Task.FromResult(Reply.Unsupported($"no binding for {r.Machine}.{r.Action}"));
        }
        if (_line == "Waiting") _ledger.Hold(Stays, _held);
        return Task.FromResult(Reply.Done());
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Line" => Reply.Ok(_line),
        "Stop" => Reply.Ok(_stop),
        "Handover" => Reply.Ok(_handover),
        "Next" => Reply.Ok(_next),
        "Found" => Reply.Ok(Found()),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private string Found()
    {
        if (_handover is not ("Failed" or "Succeeded")) return "Open";
        var after = Of("after");
        var records = new[] { Lost, Stays }.Where(id => after.Peek(id)?.ShellResume?.SequenceEqual(Argv) == true).ToList();
        if (_stop != "None" && after.Peek(Stays) is null) return "the stop's record of the terminal is gone";
        return records.Count switch { 0 => "Nowhere", 1 => "Once", _ => $"in {records.Count} records" };
    }
}
