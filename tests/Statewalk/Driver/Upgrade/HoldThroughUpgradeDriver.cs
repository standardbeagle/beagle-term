using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/hold-through-upgrade.kdl: a real session server with a terminal the user's window holds, and a real hand-over of it
/// (<see cref="HandoverHost"/>). Every request goes over the wire. Linux only.
///
/// Bindings:
///   handOver            <c>UpgradeAsync</c>, all of it; then the window's old connection ends, as it does with the old server
///   attach              <c>process.attach</c> as the first request of a new connection, which has not said yet that it is a window
///   attachLate          the same, and then it says so: nothing is kept for it any more
///   giveUp              <see cref="PtyOutputPump.WindowReturnLimit"/> passes on the terminal's clock (its StallClock)
///   act, actMeanwhile   from an agent, each on a connection of its own: <c>process.input</c>, <c>process.attach</c> with a
///                       terminal's token, <c>process.kill</c>
///   actOnFree           <c>process.input</c> alone, since the terminal lives on in the model
/// Observed: who is attached and as whose the terminal is guarded, at the server that has it; and the agent's replies. Whether the
/// terminal was the user's when an agent's request was done is the driver's to say: the window holds it, or left it less than the limit ago.
/// </summary>
sealed class HoldThroughUpgradeDriver : IScenarioDriver
{
    public const string Fixture = "a-window-holds-a-terminal";

    private readonly HandoverHost _host = new();
    private readonly string _agent = "sw-agent-" + Guid.NewGuid().ToString("N")[..8];
    private DaemonWireClient? _window;
    private string _terminal = "", _act = "Unsent";
    private bool _windowGaveUp;

    private Daemon Serving => _host.Old.HandedOver ? _host.New! : _host.Old;

    public async Task<Reply?> StartAsync()
    {
        if (!OperatingSystem.IsLinux()) return Reply.Unsupported("a terminal moves by its descriptor on Linux only");
        ProcessTokens.Issue(_agent);
        await _host.Old.StartAsync();
        _window = await _host.ConnectAsync(_host.Old, window: true);
        _terminal = await _host.SpawnAsync(_window, "cat", []);
        return null;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "handOver":
            {
                var outcome = await _host.UpgradeAsync();
                if (!outcome.Upgraded) return Reply.Refused(outcome.Stage ?? "failed", outcome.Reason);
                await _window!.DisposeAsync();
                return Reply.Done();
            }
            case "giveUp":
                if (!Serving.ProcessHandlerForTests.TryGetLiveProcess(_terminal, out var kept)) return Reply.Refused("no-terminal", "the new server does not have the terminal");
                kept.Pump.StallClock = new Later(PtyOutputPump.WindowReturnLimit);
                _windowGaveUp = true;
                return Reply.Done();
            case "attach" or "attachLate":
            {
                _window = await _host.ConnectAsync(Serving);
                var reply = await _window.RequestAsync("process.attach", new { processId = _terminal }, HandoverHost.Bound);
                if (HandoverHost.Reason(reply) is { } no) return Reply.Refused(no, null);
                if (r.Action == "attachLate") await HandoverHost.DeclareWindowAsync(_window);
                _windowGaveUp = false;
                return Reply.Done();
            }
            case "act" or "actMeanwhile":
            {
                string?[] refusals =
                [
                    await AskAsync("process.input", new { processId = _terminal, data = "eA==" }),
                    await AskAsync("process.attach", new { processId = _terminal, callerToken = ProcessTokens.TokenOf(_agent) }),
                    await AskAsync("process.kill", new { processId = _terminal }),
                ];
                // An attach is refused in its own words where somebody is attached already.
                _act = refusals.Contains(null) ? Done : refusals is ["user-held", _, "user-held"] ? "Refused" : $"RefusedOtherwise({string.Join(", ", refusals)})";
                return Reply.Done();
            }
            case "actOnFree":
                _act = await AskAsync("process.input", new { processId = _terminal, data = "eA==" }) is { } refused ? $"Refused({refused})" : Done;
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private string Done => _windowGaveUp ? "DoneToAFreeOne" : "DoneToTheUsers";

    /// <summary>The refusal, or null when it was done.</summary>
    private async Task<string?> AskAsync(string method, object args)
    {
        var agent = await _host.ConnectAsync(Serving);
        return HandoverHost.Reason(await agent.RequestAsync(method, args, HandoverHost.Bound));
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Act" => _act,
        "Terminal" when !Serving.ProcessHandlerForTests.TryGetLiveProcess(_terminal, out _) => "Gone",
        "Terminal" => TerminalNow(),
        _ => $"no observation for {machine}",
    }));

    private string TerminalNow()
    {
        Serving.ProcessHandlerForTests.TryGetLiveProcess(_terminal, out var terminal);
        var pump = terminal.Pump;
        return (pump.AttachedClientId is not null, pump.IsWindowHeld) switch
        {
            (true, true) => _host.Old.HandedOver ? "Attached" : "Held",
            (true, false) => "HeldByAnother",
            (false, _) => pump.GuardedBy == OwnershipGuard.ReturningWindow ? "Kept" : "Free",
        };
    }

    /// <summary>The system's clock, that much later.</summary>
    private sealed class Later(TimeSpan by) : TimeProvider
    {
        public override long GetTimestamp() => System.GetTimestamp() + (long)(by.TotalSeconds * TimestampFrequency);
    }

    public void Dispose()
    {
        _host.Dispose();
        ProcessTokens.Revoke(_agent);
    }
}
