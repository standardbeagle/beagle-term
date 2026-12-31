using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/program-status.kdl against one terminal of a ProcessRpcHandler: a bash (pid 1 on a
/// <see cref="FeedPty"/>) whose process table, as the daemon reads it, has claude under it, with a token minted
/// for it, held by a window connection. The terminal, the handler and the activity tick all read one test clock
/// (<see cref="ManagedProcess.StatusClock"/>, <see cref="ProcessRpcHandler.ActivityClock"/>), started at the real
/// time so the output the terminal prints (stamped by the real clock) is never in the clock's future.
///
/// Bindings (docs/features/program-status.md):
///   reportWorking / Blocked / Done / clear   the terminal prints OSC 7501 for id t1 or t2 (app claude-code)
///   stopRunning / stopEnded (environment)    process.reportActivity {state: idle, lifecycle: hook:Stop, hook:
///                                            claude, background: {tasks: [{id, status: running | completed}]}}
///   stopNothingRuns (environment)            the same with no tasks; after any Stop, and after agentQuits, the
///                                            clock moves past the background-end grace (5 s) and a tick runs
///   newTurn                                  process.reportActivity {state: working, lifecycle: hook:UserPromptSubmit}
///   (each hook with the terminal's own token; for newTurn, stranger: another terminal's; user: the window, no token)
///   lapse (clock)                            the test clock moves on 12 h 1 min; one activity tick
///   notify / ring                            the terminal prints OSC 9 or BEL; the clock first moves past the second in
///                                            which a bell only answers a key
///   answer                                   the window's user types Enter into the terminal; one activity tick
///   agentQuits                               claude leaves the process table; one activity tick
/// Observed: process.listActivity from the window — the row's programStatus (each task's record, and the one a notification makes), agent, phase.
/// </summary>
sealed class ProgramStatusDriver : IScenarioDriver
{
    public const string Fixture = "claude-under-bash";

    private static readonly IReadOnlyList<AgentProcessDetector.ProcInfo> WithClaude = [new(1, 0, "bash", []), new(2, 1, "claude", [])];
    private static readonly IReadOnlyList<AgentProcessDetector.ProcInfo> ShellOnly = [new(1, 0, "bash", [])];

    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly ProcessRpcHandler _processes;
    private readonly ActivityPublisher _publisher;
    private readonly Peer _window;
    private readonly Peer _self;
    private readonly Peer _other;
    private readonly FeedPty _pty = new(pid: 1);
    private readonly ManagedProcess _term;
    private readonly string _token;
    private readonly string _otherPid = "sw-other-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _otherToken;
    private IReadOnlyList<AgentProcessDetector.ProcInfo> _table = WithClaude;
    private int _marker;

    public ProgramStatusDriver()
    {
        _processes = new ProcessRpcHandler(new(), _clients) { ActivityClock = _time };
        _publisher = new ActivityPublisher(_processes);
        _window = new Peer(_clients);
        _window.Client.TryDeclareWindow();
        _self = new Peer(_clients);
        _other = new Peer(_clients);
        var id = "sw-term-" + Guid.NewGuid().ToString("N")[..8];
        _term = new ManagedProcess(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = "bash", Name = "bash",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, _pty, onExited: null, hasScreen: true) { ProcessTable = () => _table, StatusClock = _time };
        _term.AttachAndStartReading(_window.Client);
        _processes.SeedProcessForTest(_term);
        _processes.SeedOwnerForTest(id, _window.Client.Id);
        _token = ProcessTokens.Issue(id);
        _otherToken = ProcessTokens.Issue(_otherPid);
    }

    /// <summary>The fixture: claude is found under the shell, its turn is under way, and it has reported nothing.</summary>
    public Task<Reply?> StartAsync()
    {
        _term.RunsAnotherAgentThan("none", Now);
        return Task.FromResult(_term.DetectedAgent == "claude" ? null : Reply.Fault("claude was not found under the shell"));
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public void Dispose()
    {
        _publisher.Dispose();
        ProcessTokens.Revoke(_term.Model.Id);
        ProcessTokens.Revoke(_otherPid);
        try { _term.Dispose(); } catch (Exception) { }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        var task = r.Instance!;
        switch (r.Action)
        {
            case "reportWorking":
                return await PrintAsync($"7501;state=working:id={task}:app=claude-code");
            case "reportBlocked":
                return await PrintAsync($"7501;state=blocked:kind=question:id={task}:app=claude-code");
            case "reportDone":
                return await PrintAsync($"7501;state=done:id={task}:app=claude-code");
            case "clear":
                return await PrintAsync($"7501;state=clear:id={task}");
            case "notify":
                return await PrintAsync("9;Waiting for you");
            case "ring":
                _time.Advance(TimeSpan.FromSeconds(2));
                return await FeedAsync("\a", "the bell");
            case "answer":
                _term.WriteInput(Convert.ToBase64String("\r"u8), fromUser: true);
                _publisher.Poll(Now);
                return Reply.Done();
            case "stopRunning":
            case "stopEnded":
            case "stopNothingRuns":
            case "newTurn":
            {
                var (peer, token) = r.Role switch
                {
                    "stranger" => (_other, _otherToken),
                    "user" => (_window, (string?)null),
                    _ => (_self, _token),
                };
                JsonArray? tasks = r.Action switch
                {
                    "stopRunning" => [new JsonObject { ["id"] = task, ["type"] = "subagent", ["status"] = "running" }],
                    "stopEnded" => [new JsonObject { ["id"] = task, ["type"] = "subagent", ["status"] = "completed" }],
                    "stopNothingRuns" => [],
                    _ => null,
                };
                var refused = r.Action == "newTurn"
                    ? await HookAsync(peer, token, ActivityClassifier.Working, "hook:UserPromptSubmit", null)
                    : await HookAsync(peer, token, ActivityClassifier.Idle, ManagedProcess.StopHookSource, tasks);
                if (refused is not null) return refused;
                if (r.Action != "newTurn") PastBackgroundGrace();
                return Reply.Done();
            }
            case "lapse":
                _time.Advance(TimeSpan.FromHours(12) + TimeSpan.FromMinutes(1));
                _publisher.Poll(Now);
                return Reply.Done();
            case "agentQuits":
                _table = ShellOnly;
                _term.RunsAnotherAgentThan("none", Now);
                _publisher.Poll(Now);
                PastBackgroundGrace();
                return _term.DetectedAgent is null ? Reply.Done() : Reply.Fault("claude is still found under the shell");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>
    /// Background work that has just ended keeps the turn "working · background" for
    /// <see cref="ActivityClassifier.BackgroundEndGrace"/> (a gap between two tasks is not the end of them): what the
    /// model holds the daemon to is what it says once that grace is over. The clock moves past it, and a tick runs.
    /// </summary>
    private void PastBackgroundGrace()
    {
        _time.Advance(ActivityClassifier.BackgroundEndGrace + TimeSpan.FromSeconds(1));
        _publisher.Poll(Now);
    }

    /// <summary>A Claude Code hook as bctl's activity hook sends it; a refusal, or null.</summary>
    private async Task<Reply?> HookAsync(Peer peer, string? token, string state, string lifecycle, JsonArray? tasks)
    {
        var args = new JsonObject
        {
            ["processId"] = _term.Model.Id, ["state"] = state, ["lifecycle"] = lifecycle, ["hook"] = ClaudeHookScope.Agent,
        };
        if (token is not null) args["callerToken"] = token;
        else args["window"] = true;
        if (tasks is not null) args["background"] = new JsonObject { ["tasks"] = tasks };
        var frame = await Rpc.CallAsync(_processes, peer, "process.reportActivity", args);
        if (Rpc.Refusal(frame) is { } refused) return refused;
        _publisher.Poll(Now);
        return null;
    }

    private Task<Reply> PrintAsync(string payload) => FeedAsync($"\u001b]{payload}\u001b\\", $"the report '{payload}'");

    /// <summary>
    /// The terminal prints <paramref name="bytes"/>, then a marker record; waits until the marker is applied. The marker is
    /// another program's (its app), so it is no report of the agent's.
    /// </summary>
    private async Task<Reply> FeedAsync(string bytes, string what)
    {
        var marker = "zz-marker-" + ++_marker;
        _pty.Feed($"{bytes}\u001b]7501;state=done:id={marker}:app=statewalk-marker\u001b\\");
        if (!await Waits.UntilAsync(() => _term.ProgramStatus.Any(v => v.Record.Id == marker)))
            return Reply.Fault($"{what} was never applied");
        _pty.Feed($"\u001b]7501;state=clear:id={marker}\u001b\\");
        if (!await Waits.UntilAsync(() => !_term.ProgramStatus.Any(v => v.Record.Id == marker)))
            return Reply.Fault("the marker record was never cleared");
        return Reply.Done();
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        var frame = await Rpc.CallAsync(_processes, _window, "process.listActivity", new JsonObject { ["window"] = true });
        if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"process.listActivity refused: {refused.Code}");
        var row = frame.GetProperty("result").GetProperty("processes").EnumerateArray()
            .FirstOrDefault(p => p.GetProperty("processId").GetString() == _term.Model.Id);
        if (row.ValueKind == JsonValueKind.Undefined) return Reply.Fault("the terminal is not listed");
        switch (machine)
        {
            case "Terminal":
                return Reply.Ok(row.TryGetProperty("agent", out var a) && a.ValueKind == JsonValueKind.String
                    ? a.GetString() == "claude" ? "Present" : $"Other({a.GetString()})"
                    : "Gone");
            case "Turn":
                return Reply.Ok(row.TryGetProperty("phase", out var ph) && ph.ValueKind == JsonValueKind.String && ph.GetString() == "background"
                    ? "Background" : "Foreground");
        }
        var none = machine == "Word" ? "None" : "Absent";
        if (machine == "Word") instance = ProgramStatusSet.NotificationId;
        if (!row.TryGetProperty("programStatus", out var records) || records.ValueKind != JsonValueKind.Array) return Reply.Ok(none);
        var record = records.EnumerateArray().FirstOrDefault(x => x.TryGetProperty("id", out var i) && i.GetString() == instance);
        if (record.ValueKind == JsonValueKind.Undefined) return Reply.Ok(none);
        return Reply.Ok(record.GetProperty("state").GetString() switch
        {
            "working" => "Working",
            "blocked" => machine == "Word" ? "Asking" : "Blocked",
            "done" => "Done",
            var s => $"Other({s})",
        });
    }
}
