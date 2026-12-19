using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/outcome-settle-race.kdl against one claude terminal of a ProcessRpcHandler and its activity tick
/// (ActivityPublisher, which keeps turn outcomes), on a test clock. A turn is its hooks: UserPromptSubmit, the clock
/// past ActivityPublisher.MinTurn, then Stop with the turn's last words ("first", "second") as its evidence — each
/// followed by a tick, which is what records the outcome.
///
/// Bindings:
///   firstEnds / secondEnds   a turn as above
///   read                     process.listActivity from the window: the outcome it shows (A), and its `at`
///   settleLands              process.settleOutcome {processId, at: the outcome read}
/// Observed: process.listActivity's outcome (null, said "first", said "second").
/// </summary>
sealed class OutcomeSettleDriver : IScenarioDriver
{
    public const string Fixture = "agent-turns";

    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly ProcessRpcHandler _processes;
    private readonly ActivityPublisher _publisher;
    private readonly Peer _window;
    private readonly Peer _self;
    private readonly FeedPty _pty = new(pid: 1);
    private readonly ManagedProcess _term;
    private readonly string _token;
    private long? _readAt;
    private string _read = "Idle";

    public OutcomeSettleDriver()
    {
        _processes = new ProcessRpcHandler(new(), _clients) { ActivityClock = _time };
        _publisher = new ActivityPublisher(_processes);
        _window = new Peer(_clients);
        _window.Client.TryDeclareWindow();
        _self = new Peer(_clients);
        var id = "sw-outcome-" + Guid.NewGuid().ToString("N")[..8];
        _term = new ManagedProcess(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, _pty, onExited: null, hasScreen: true) { ProcessTable = () => [], StatusClock = _time };
        _term.AttachAndStartReading(_window.Client);
        _processes.SeedProcessForTest(_term);
        _processes.SeedOwnerForTest(id, _window.Client.Id);
        _token = ProcessTokens.Issue(id);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public void Dispose()
    {
        _publisher.Dispose();
        ProcessTokens.Revoke(_term.Model.Id);
        try { _term.Dispose(); } catch (Exception) { }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "firstEnds": return await TurnAsync("first");
            case "secondEnds": return await TurnAsync("second");
            case "read":
            {
                var row = await RowAsync();
                if (row is not { } listed || !listed.TryGetProperty("outcome", out var o) || o.ValueKind != JsonValueKind.Object)
                    return Reply.Fault("no outcome to read");
                _readAt = o.GetProperty("at").GetInt64();
                _read = "Seen";
                return Reply.Done();
            }
            case "settleLands":
            {
                var frame = await Rpc.CallAsync(_processes, _window, "process.settleOutcome",
                    new JsonObject { ["processId"] = _term.Model.Id, ["at"] = _readAt, ["window"] = true });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                _publisher.Poll(Now);
                _read = "Landed";
                return Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<Reply> TurnAsync(string said)
    {
        if (await HookAsync("UserPromptSubmit", ActivityClassifier.Working, null) is { } a) return a;
        _publisher.Poll(Now);
        _time.Advance(ActivityPublisher.MinTurn + TimeSpan.FromSeconds(1));
        _publisher.Poll(Now);
        if (await HookAsync("Stop", ActivityClassifier.Idle, said) is { } b) return b;
        _time.Advance(TimeSpan.FromSeconds(1));
        _publisher.Poll(Now);
        return Reply.Done();
    }

    private async Task<Reply?> HookAsync(string hook, string state, string? evidence)
    {
        var args = new JsonObject
        {
            ["processId"] = _term.Model.Id, ["callerToken"] = _token, ["hook"] = ClaudeHookScope.Agent,
            ["state"] = state, ["lifecycle"] = "hook:" + hook, ["event"] = hook,
        };
        if (evidence is not null) args["evidence"] = evidence;
        return Rpc.Refusal(await Rpc.CallAsync(_processes, _self, "process.reportActivity", args));
    }

    private async Task<JsonElement?> RowAsync()
    {
        var frame = await Rpc.CallAsync(_processes, _window, "process.listActivity", new JsonObject { ["window"] = true });
        if (Rpc.Refusal(frame) is not null) return null;
        var row = frame.GetProperty("result").GetProperty("processes").EnumerateArray()
            .FirstOrDefault(p => p.GetProperty("processId").GetString() == _term.Model.Id);
        return row.ValueKind == JsonValueKind.Undefined ? null : row;
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Read") return Reply.Ok(_read);
        var row = await RowAsync();
        if (row is not { } listed) return Reply.Fault("the terminal is not listed");
        if (!listed.TryGetProperty("outcome", out var o) || o.ValueKind != JsonValueKind.Object) return Reply.Ok("None");
        return Reply.Ok(o.GetProperty("said").GetString() switch
        {
            "first" => "A",
            "second" => "B",
            var s => $"Other({s})",
        });
    }
}
