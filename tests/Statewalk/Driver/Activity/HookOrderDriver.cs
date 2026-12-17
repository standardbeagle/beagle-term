using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/activity-hook-order.kdl against one claude terminal of a ProcessRpcHandler on a test clock
/// (<see cref="ProcessRpcHandler.ActivityClock"/>). The agent fired four hooks in this order — PreToolUse toolu_x,
/// PostToolUse toolu_x, Stop, SessionEnd — one second apart, each stamped with when it fired (<c>at</c>, as
/// <c>beaglectl activity hook</c> stamps it); the model says in which order they land, and each lands as one
/// process.reportActivity with the terminal's own token. Nothing has to be paused: the order of arrival IS the
/// interleaving, and the daemon handles each request start to finish under the terminal's activity lock.
/// Observed: process.listActivity's state (Turn: Working, else Rest — or Gone when no lifecycle report is in force),
/// and the daemon's own account of what runs (Tool: ManagedProcess.AgentWorkForTest).
/// </summary>
sealed class HookOrderDriver : IScenarioDriver
{
    public const string Fixture = "claude-turn-hooks";

    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly ProcessRpcHandler _processes;
    private readonly Peer _window;
    private readonly Peer _self;
    private readonly FeedPty _pty = new(pid: 1);
    private readonly ManagedProcess _term;
    private readonly string _token;
    private readonly long _base;
    private readonly HashSet<string> _delivered = new(StringComparer.Ordinal);

    public HookOrderDriver()
    {
        _processes = new ProcessRpcHandler(new(), _clients) { ActivityClock = _time };
        _window = new Peer(_clients);
        _window.Client.TryDeclareWindow();
        _self = new Peer(_clients);
        var id = "sw-order-" + Guid.NewGuid().ToString("N")[..8];
        _term = new ManagedProcess(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, _pty, onExited: null, hasScreen: true) { ProcessTable = () => [], StatusClock = _time };
        _term.AttachAndStartReading(_window.Client);
        _processes.SeedProcessForTest(_term);
        _processes.SeedOwnerForTest(id, _window.Client.Id);
        _token = ProcessTokens.Issue(id);
        // The hooks fired in the last half minute; they land now, in the model's order.
        _base = _time.GetUtcNow().AddSeconds(-30).ToUnixTimeMilliseconds();
    }

    public async Task<Reply?> StartAsync() =>
        await HookAsync("UserPromptSubmit", ActivityClassifier.Working, 0, null) is { } refused
            ? Reply.Fault($"the fixture's UserPromptSubmit was refused: {refused.Code}")
            : null;

    public void Dispose()
    {
        ProcessTokens.Revoke(_term.Model.Id);
        try { _term.Dispose(); } catch (Exception) { }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        _time.Advance(TimeSpan.FromMilliseconds(50));
        var (hook, state, second, tool) = r.Action switch
        {
            "deliverPre" or "deliverPreLate" => ("PreToolUse", ActivityClassifier.Working, 1, "toolu_x"),
            "deliverPost" or "deliverPostLate" => ("PostToolUse", ActivityClassifier.Working, 2, "toolu_x"),
            "deliverStop" or "deliverStopLate" => ("Stop", ActivityClassifier.Idle, 3, (string?)null),
            "deliverEnd" => ("SessionEnd", (string?)null, 4, (string?)null),
            _ => (null, null, 0, null),
        };
        if (hook is null) return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        _delivered.Add(r.Machine!);
        return await HookAsync(hook, state, second, tool) ?? Reply.Done();
    }

    private async Task<Reply?> HookAsync(string hook, string? state, int second, string? toolUseId)
    {
        var args = new JsonObject
        {
            ["processId"] = _term.Model.Id, ["callerToken"] = _token, ["hook"] = ClaudeHookScope.Agent, ["event"] = hook,
            ["at"] = _base + second * 1000L,
        };
        if (state is not null) { args["state"] = state; args["lifecycle"] = "hook:" + hook; }
        if (toolUseId is not null) { args["toolUseId"] = toolUseId; args["toolName"] = "Bash"; }
        var frame = await Rpc.CallAsync(_processes, _self, "process.reportActivity", args);
        return Rpc.Refusal(frame);
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Tool": return Reply.Ok(_term.AgentWorkForTest.Tools > 0 ? "Running" : "NotRunning");
            case "Pre" or "Post" or "Stop" or "End": return Reply.Ok(_delivered.Contains(machine) ? "Delivered" : "Pending");
        }
        var frame = await Rpc.CallAsync(_processes, _window, "process.listActivity", new JsonObject { ["window"] = true });
        if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"process.listActivity refused: {refused.Code}");
        var row = frame.GetProperty("result").GetProperty("processes").EnumerateArray()
            .FirstOrDefault(p => p.GetProperty("processId").GetString() == _term.Model.Id);
        if (row.ValueKind == JsonValueKind.Undefined) return Reply.Fault("the terminal is not listed");
        if (row.GetProperty("state").GetString() == ActivityClassifier.Working) return Reply.Ok("Working");
        return Reply.Ok(_term.LifecycleForTest is null ? "Gone" : "Rest");
    }
}
