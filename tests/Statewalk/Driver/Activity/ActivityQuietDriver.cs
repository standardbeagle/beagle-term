using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/activity-quiet.kdl against one claude terminal of a ProcessRpcHandler (a <see cref="FeedPty"/> that prints
/// nothing, so silence is the test clock's to make), held by a window connection, with a token minted for it. The
/// handler and the terminal read one test clock (<see cref="ProcessRpcHandler.ActivityClock"/>,
/// <see cref="ManagedProcess.StatusClock"/>). The process table is empty: the CPU of processes under the terminal
/// cannot be read here, so quiet rests on the hooks alone — which is what the model is about.
///
/// Bindings (what <c>beaglectl activity hook</c> sends, with the terminal's own token):
///   prompt / stop                 process.reportActivity {state, lifecycle: hook:UserPromptSubmit | hook:Stop, event}
///   toolStarts / toolEnds         {state: working, lifecycle: hook:PreToolUse | hook:PostToolUse, event, toolUseId: toolu_1}
///   subStarts / subEnds           {event: SubagentStart | SubagentStop, agentId: a-1, agentType: Explore}
///   silenceBusy / AtRest / Stuck  the test clock moves on ten minutes
/// Observed: process.listActivity from the window — the row's state (Turn) and quiet (Display); the daemon's own
/// account of what runs (Tool, Sub: ManagedProcess.AgentWorkForTest) and how long since the last hook (Silence).
/// </summary>
sealed class ActivityQuietDriver : IScenarioDriver
{
    public const string Fixture = "claude-quiet";

    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly ProcessRpcHandler _processes;
    private readonly Peer _window;
    private readonly Peer _self;
    private readonly FeedPty _pty = new(pid: 1);
    private readonly ManagedProcess _term;
    private readonly string _token;
    // Every tool call and subagent has its own id, as Claude Code gives it: an id whose end has been heard is over for good.
    private int _tool, _sub;

    public ActivityQuietDriver()
    {
        _processes = new ProcessRpcHandler(new(), _clients) { ActivityClock = _time };
        _window = new Peer(_clients);
        _window.Client.TryDeclareWindow();
        _self = new Peer(_clients);
        var id = "sw-quiet-" + Guid.NewGuid().ToString("N")[..8];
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

    public async Task<Reply?> StartAsync() =>
        await HookAsync("UserPromptSubmit", ActivityClassifier.Working) is { } refused
            ? Reply.Fault($"the fixture's UserPromptSubmit was refused: {refused.Code}")
            : null;

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public void Dispose()
    {
        ProcessTokens.Revoke(_term.Model.Id);
        try { _term.Dispose(); } catch (Exception) { }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        // Each hook lands a moment after the last: the daemon stamps it with the clock, and ordering is by that stamp.
        _time.Advance(TimeSpan.FromMilliseconds(10));
        var refused = r.Action switch
        {
            "prompt" => await HookAsync("UserPromptSubmit", ActivityClassifier.Working),
            "stop" => await HookAsync("Stop", ActivityClassifier.Idle),
            "toolStarts" => await HookAsync("PreToolUse", ActivityClassifier.Working, toolUseId: $"toolu_{++_tool}", toolName: "Bash"),
            "toolEnds" => await HookAsync("PostToolUse", ActivityClassifier.Working, toolUseId: $"toolu_{_tool}", toolName: "Bash"),
            "subStarts" => await HookAsync("SubagentStart", null, agentId: $"a-{++_sub}", agentType: "Explore"),
            "subEnds" => await HookAsync("SubagentStop", null, agentId: $"a-{_sub}", agentType: "Explore"),
            "silenceBusy" or "silenceAtRest" or "silenceStuck" => Silence(),
            _ => Reply.Unsupported($"no binding for {r.Machine}.{r.Action}"),
        };
        return refused ?? Reply.Done();
    }

    private Reply? Silence()
    {
        _time.Advance(TimeSpan.FromMinutes(10));
        return null;
    }

    private async Task<Reply?> HookAsync(string hook, string? state, string? toolUseId = null, string? toolName = null,
        string? agentId = null, string? agentType = null)
    {
        var args = new JsonObject
        {
            ["processId"] = _term.Model.Id, ["callerToken"] = _token, ["hook"] = ClaudeHookScope.Agent, ["event"] = hook,
        };
        if (state is not null) { args["state"] = state; args["lifecycle"] = "hook:" + hook; }
        if (toolUseId is not null) args["toolUseId"] = toolUseId;
        if (toolName is not null) args["toolName"] = toolName;
        if (agentId is not null) args["agentId"] = agentId;
        if (agentType is not null) args["agentType"] = agentType;
        var frame = await Rpc.CallAsync(_processes, _self, "process.reportActivity", args);
        return Rpc.Refusal(frame);
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        var work = _term.AgentWorkForTest;
        switch (machine)
        {
            case "Tool": return Reply.Ok(work.Tools > 0 ? "Running" : "None");
            case "Sub": return Reply.Ok(work.Subagents > 0 ? "Running" : "None");
            case "Silence":
                return Reply.Ok(work.LastHeardAt is { } heard && Now - heard >= ActivityQuiet.After ? "Long" : "Fresh");
        }
        var frame = await Rpc.CallAsync(_processes, _window, "process.listActivity", new JsonObject { ["window"] = true });
        if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"process.listActivity refused: {refused.Code}");
        var row = frame.GetProperty("result").GetProperty("processes").EnumerateArray()
            .FirstOrDefault(p => p.GetProperty("processId").GetString() == _term.Model.Id);
        if (row.ValueKind == JsonValueKind.Undefined) return Reply.Fault("the terminal is not listed");
        return machine switch
        {
            "Turn" => Reply.Ok(row.GetProperty("state").GetString() == ActivityClassifier.Working ? "Working" : "Rest"),
            "Display" => Reply.Ok(row.TryGetProperty("quiet", out var q) && q.ValueKind == JsonValueKind.Object ? "Quiet" : "Calm"),
            _ => Reply.Unsupported($"no observation for {machine}"),
        };
    }
}
