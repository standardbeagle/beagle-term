using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Shutdown;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/resume-line-handover.kdl against the real ledger and its file. The daemon's part is played as ProcessRpcHandler,
/// ShutdownPlanner and the live upgrade play it: the hold is written again after every step while the line waits, a stop
/// records what it saw when it looked, and the successor and the server that starts afterwards are ledgers of their own over
/// the same file.
/// </summary>
sealed class ResumeLineDriver : IScenarioDriver
{
    public const string Fixture = "a-shell-holding-a-line";

    private const string Lost = "lost", Shell = "shell";
    private static readonly string[] Argv = ["claude", "--resume", "s-1"];

    private readonly string _root;
    private readonly ShutdownLedger _ledger, _successor;
    private readonly LedgerDecision _decision;
    private readonly HeldShellResume _held;
    private LedgerTerminal? _seen;
    private string _line = "Waiting", _shell = "Runs", _stop = "None", _handover = "NotYet", _next = "Nothing";

    public ResumeLineDriver(string root)
    {
        Directory.CreateDirectory(_root = root);
        Of("older").Record(ShutdownPlanner.ActionStop, [new(Lost, ActivityClassifier.Idle, "claude", "bash") { ShellResume = Argv }]);
        (_ledger, _successor) = (Of("this"), Of("next"));
        _decision = _ledger.Take(Lost, heldBy: Shell) ?? throw new InvalidOperationException("the lost terminal's record was not there");
        _held = new HeldShellResume(_decision, Argv);
    }

    private HashSet<string> Moved() => _shell == "Runs" ? [Shell] : ["another"];

    private ShutdownLedger Of(string instanceId) => new(Path.Combine(_root, ShutdownLedger.FileName), instanceId);

    /// <summary>What the daemon would record of the shell now: the agent and its line, until the line is given up.</summary>
    private LedgerTerminal Look() => _line switch
    {
        "Back" or "BackLate" => new(Shell, ActivityClassifier.Idle, null, "bash"),
        "Waiting" => new(Shell, ActivityClassifier.Idle, "claude", "bash") { ShellResume = Argv, Held = _held },
        _ => new(Shell, ActivityClassifier.Working, "claude", "bash") { ShellResume = Argv },
    };

    private void GiveUp(string line)
    {
        _held.GivenUpWhy = "the driver says so";
        _held.End();
        _ledger.PutBack(_decision, Argv, Shell, byHand: false);
        _line = line;
    }

    private void Type(string line)
    {
        _ledger.Typing(Shell, Argv, byHand: true);
        _held.End();
        _ledger.Typing(Shell, Argv, byHand: false);
        _ledger.Release(Shell);
        _line = line;
    }

    public Task<Reply?> StartAsync() => Task.FromResult<Reply?>(null);

    public void Dispose() { }

    public Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "giveBack": GiveUp("Back"); break;
            case "giveBackLate": GiveUp("BackLate"); break;
            case "type": Type("Typed"); break;
            case "typeLate": Type("TypedLate"); break;
            case "shellEnds":
                GiveUp("Back");
                _shell = "Gone";
                break;
            case "look":
                _seen = Look();
                _stop = "Looked";
                break;
            case "announce":
                _ledger.Record(ShutdownPlanner.ActionStop, [_seen!]);
                _stop = "Announced";
                break;
            case "ask":
                _ledger.Record(ShutdownPlanner.ActionStop, [_seen!]);
                _ledger.Leaving();
                _stop = "Asked";
                break;
            case "settle":
                _ledger.Settle(_shell == "Runs" ? [Shell] : []);
                _stop = "Final";
                break;
            case "cancel":
                _ledger.ForgetOwn();
                _stop = "None";
                break;
            case "handOver":
                _ledger.HandOver(ShutdownPlanner.ActionReplace, [], Moved());
                _handover = "UnderWay";
                break;
            case "adopt":
                _successor.Adopted(Moved());
                _next = "Adopted";
                break;
            case "fails" or "failsRecorded" or "failsTyped":
                _ledger.HandoverFailed();
                _handover = "Failed";
                break;
            case "succeeds" or "succeedsTyped":
                if (_next == "Nothing") _successor.Adopted(Moved());
                _ledger.HandedOn();
                if (_line == "Waiting") _successor.Hold(Shell, new HeldShellResume(_decision, Argv), shell: true);
                _handover = "Succeeded";
                break;
            default: return Task.FromResult(Reply.Unsupported($"no binding for {r.Machine}.{r.Action}"));
        }
        if (_line == "Waiting" && _handover != "Succeeded") _ledger.Hold(Shell, _held, shell: true);
        return Task.FromResult(Reply.Done());
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Line" => Reply.Ok(_line),
        "Shell" => Reply.Ok(_shell),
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
        var records = new[] { Lost, Shell }.Where(id => after.Peek(id)?.ShellResume?.SequenceEqual(Argv) == true).ToList();
        if (_handover == "Failed" && _shell == "Runs" && _stop is "Announced" or "Asked" or "Final" && after.Peek(Shell) is null) return "the stop's record of the terminal is gone";
        return records.Count switch { 0 => "Nowhere", 1 => "Once", _ => $"in {records.Count} records" };
    }
}
