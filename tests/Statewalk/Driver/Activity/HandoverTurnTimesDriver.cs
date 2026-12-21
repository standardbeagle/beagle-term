using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/handover-turn-times.kdl against one claude terminal and the daemons that hold it in turn, each a
/// ProcessRpcHandler with its own activity tick (ActivityPublisher), on one test clock. A hand-over is the donor's
/// DescribeForHandover through the manifest's JSON into the next one's RestoreActivity and AdoptHandedOver, as a live
/// upgrade does it; the processes and descriptors around it are not started.
///
/// Bindings:
///   begins                        UserPromptSubmit and a tick, whose time is when the turn began
///   ends                          the clock past ActivityPublisher.MinTurn, then Stop and a tick
///   read                          process.settleOutcome {at: the outcome listed}
///   handsOver / handsOverOlder    the hand-over, a minute later; the older build's manifest has no turn and no attention
/// Observed: process.listActivity's state, turnStartedAt and outcome on the daemon that holds the terminal.
/// </summary>
sealed class HandoverTurnTimesDriver : IScenarioDriver
{
    public const string Fixture = "handed-agent-turns";

    /// <summary>One daemon's half: its handler, its tick and the terminal as it holds it.</summary>
    private sealed record Holder(ProcessRpcHandler Processes, ActivityPublisher Publisher, ManagedProcess Term, Peer Window, Peer Self);

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly string _id = "sw-turns-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _token;
    private readonly List<Holder> _all = [];
    private Holder _now;
    private long? _began;

    public HandoverTurnTimesDriver()
    {
        _token = ProcessTokens.Issue(_id);
        _now = NewHolder();
        _now.Processes.SeedProcessForTest(_now.Term);
        _now.Publisher.Poll(Now);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private Holder NewHolder()
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var processes = new ProcessRpcHandler(new(), clients) { ActivityClock = _time };
        var publisher = new ActivityPublisher(processes) { Ledger = new() };
        processes.TurnStartedAt = publisher.TurnStartedAt;
        var window = new Peer(clients);
        window.Client.TryDeclareWindow();
        var term = new ManagedProcess(new ProcessModel
        {
            Id = _id, SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, new FeedPty(pid: 1), onExited: null, hasScreen: true) { ProcessTable = () => [], StatusClock = _time };
        var holder = new Holder(processes, publisher, term, window, new Peer(clients));
        _all.Add(holder);
        return holder;
    }

    public void Dispose()
    {
        ProcessTokens.Revoke(_id);
        foreach (var h in _all)
        {
            h.Publisher.Dispose();
            try { h.Term.Dispose(); } catch (Exception) { }
        }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "begins":
                if (await HookAsync("UserPromptSubmit", ActivityClassifier.Working, null) is { } a) return a;
                _now.Publisher.Poll(Now);
                _began = ActivityPublisher.WireMs(Now);
                return Reply.Done();
            case "ends":
                _time.Advance(ActivityPublisher.MinTurn + TimeSpan.FromSeconds(1));
                if (await HookAsync("Stop", ActivityClassifier.Idle, "done") is { } b) return b;
                _now.Publisher.Poll(Now);
                return Reply.Done();
            case "read":
            {
                if (await RowAsync() is not { } row || Outcome(row) is not { } outcome) return Reply.Fault("no outcome to read");
                var frame = await Rpc.CallAsync(_now.Processes, _now.Window, "process.settleOutcome",
                    new JsonObject { ["processId"] = _id, ["at"] = outcome.GetProperty("at").GetInt64(), ["window"] = true });
                return Rpc.Refusal(frame) ?? Reply.Done();
            }
            case "handsOver": return HandOver(older: false);
            case "handsOverOlder": return HandOver(older: true);
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private Reply HandOver(bool older)
    {
        _time.Advance(TimeSpan.FromMinutes(1));
        _now.Publisher.Poll(Now);
        var described = _now.Processes.DescribeForHandover(_now.Term, 0, -1, screen: null);
        if (older) described = described with { Turn = null, Attention = null };
        var handed = JsonSerializer.Deserialize<HandedProcess>(JsonSerializer.Serialize(described, HandoverManifest.Json), HandoverManifest.Json)!;

        var next = NewHolder();
        _time.Advance(TimeSpan.FromSeconds(1));
        next.Term.RestoreActivity(handed.Activity, Now);
        using (next.Publisher.HoldTicks()) next.Processes.AdoptHandedOver(next.Term, handed);
        next.Publisher.Poll(Now);
        _now = next;
        return Reply.Done();
    }

    private async Task<Reply?> HookAsync(string hook, string state, string? evidence)
    {
        var args = new JsonObject
        {
            ["processId"] = _id, ["callerToken"] = _token, ["hook"] = ClaudeHookScope.Agent,
            ["state"] = state, ["lifecycle"] = "hook:" + hook, ["event"] = hook,
        };
        if (evidence is not null) args["evidence"] = evidence;
        return Rpc.Refusal(await Rpc.CallAsync(_now.Processes, _now.Self, "process.reportActivity", args));
    }

    private async Task<JsonElement?> RowAsync()
    {
        var frame = await Rpc.CallAsync(_now.Processes, _now.Window, "process.listActivity", new JsonObject { ["window"] = true });
        if (Rpc.Refusal(frame) is not null) return null;
        var row = frame.GetProperty("result").GetProperty("processes").EnumerateArray()
            .FirstOrDefault(p => p.GetProperty("processId").GetString() == _id);
        return row.ValueKind == JsonValueKind.Undefined ? null : row;
    }

    private static JsonElement? Outcome(JsonElement row) =>
        row.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.Object ? o : null;

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Upgrade") return Reply.Ok(_all.Count switch { 1 => "First", 2 => "Second", _ => "Third" });
        if (await RowAsync() is not { } row) return Reply.Fault("the terminal is not listed");
        long? since = row.TryGetProperty("turnStartedAt", out var at) && at.ValueKind == JsonValueKind.Number ? at.GetInt64() : null;
        if (row.GetProperty("state").GetString() == ActivityClassifier.Working)
            return Reply.Ok(since is null ? "RunningUnknown" : since == _began ? "Running" : "MadeUp");
        return Reply.Ok(Outcome(row) is null ? "None" : "Ended");
    }
}
