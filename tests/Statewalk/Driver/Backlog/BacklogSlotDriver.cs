using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.SessionServer.LiveUpgrade;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/backlog-slot.kdl against a BacklogService with a running cap of one, wired as the daemon wires it to a
/// ProcessRpcHandler that holds the first item's claude terminal (a <see cref="FeedPty"/> that prints nothing: the state
/// is its hooks'). The items behind it start in fake terminals. Handler, terminal and service read one test clock.
///
/// Bindings (what <c>bctl activity hook</c> sends, with the terminal's own token), each followed by one service tick:
///   prompt                    process.reportActivity {state: working, lifecycle: hook:UserPromptSubmit}
///   stopDone                  BacklogService.SetLanding, as `bctl backlog done` calls it, and stopSilent's report
///   stopSilent / Asked / Behind {state: idle, lifecycle: hook:Stop, background {tasks, wakeups: 0, said}}
///   stopElsewhere             stopBehind's report, of a job whose processes use nothing of this host
///   jobComesHere              those processes use a whole core for a minute
///   stopWaiting               stopBehind's report, and a fleet-run in the process table under the agent's command shell
///   waitInTurn                {event: PreToolUse, toolName: Bash} with that same process
///   stopWithHelper            stopWaiting's report with a running subagent in it
///   runEnds                   that process is gone; {event: PostToolUse}, or the prompt the ended job wakes the agent with
///   askWhileBuilding          the wait a posted question holds on the terminal (ManagedProcess.BeginUserWait), with the turn going on
///   answered                  its answer
///   stopUnsaid                the same without background (a Claude Code that does not say)
///   reminder                  {state: idle, lifecycle: hook:Notification}, Claude Code's idle reminder
///   helperBegins              {event: SubagentStart, agentId: a2}; no SubagentStop ever follows
///   lateHelperStart           the same, fired just before the last Stop
///   lateStop                  stopSilent's Stop, fired just before the last prompt
///   minutesPass…, quarterPasses…  the test clock moves on five (fifteen) minutes, in half minutes with a tick after each;
///                             a job on this host uses a whole core meanwhile (ProcessRpcHandler.HostCpuOverride)
///   minutesPassSilent, minutesPassReminded  five minutes, with BacklogService.CloseFinishedAsync after each tick; reminders are counted at BacklogService.AskAgent
///   closes                    the grace passes, and BacklogService.CloseFinishedAsync ends the terminal
///   landed, changedByHand     what the look at git writes on the item (BacklogItem.Landing)
///   restart                   a second handler and service over the same backlog.db, given the terminal by its description in a manifest
///                             (ProcessRpcHandler.DescribeForHandover, through JSON); a question's caller asks again, as bctl does
///   endsWhile…                the item behind ends (BacklogService.OnExited) and another one is queued
/// Observed: the item's slot (BacklogService.SlotOf), the subagents its hooks say run, the reminders its agent had, the state of the item behind it, and the count both give.
/// </summary>
sealed class BacklogSlotDriver : IScenarioDriver
{
    public const string Fixture = "backlog-one-slot";

    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly Peer _self;
    private readonly FeedPty _pty = new(pid: 1) { SupportsCancellableRead = true };
    private readonly string _token;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "sw-backlog-" + Guid.NewGuid().ToString("N")[..8]);
    /// <summary>The session server: its terminals and its backlog. A restart replaces all three.</summary>
    private ProcessRpcHandler _processes;
    private ManagedProcess _term;
    private BacklogService _backlog;
    private int _servers;
    /// <summary>Reminders since the user began a turn, over all servers.</summary>
    private int _reminders;
    private readonly HashSet<string> _others = [];
    private string _item = "", _next = "";
    private DateTimeOffset _promptedAt, _stoppedAt;
    /// <summary>Whether the background job runs on this host, and what it has used of it so far.</summary>
    private bool _jobHere;
    private TimeSpan _cpu;
    private ManagedProcess.UserWait? _question;
    /// <summary>The agent and an MCP server of its; then the command it runs, when that waits for a booked run.</summary>
    private static readonly AgentProcessDetector.ProcInfo[] s_agent = [Proc(1, 0, "claude"), Proc(2, 1, "node", "mcp.js")],
        s_waiting = [.. s_agent, Proc(3, 1, "bash", "-c", "suite"), Proc(4, 3, "bash", "/x/fleet-run", "--", "./test")];
    private volatile bool _waitsForRun;
    /// <summary>The tool call it waits in, while its turn is open.</summary>
    private int _toolCalls;
    private bool _inTool;

    private static AgentProcessDetector.ProcInfo Proc(int pid, int parent, params string[] line) => new(pid, parent, line[0], line[1..], CpuTicks: 0);

    public BacklogSlotDriver()
    {
        Directory.CreateDirectory(_folder);
        _processes = NewProcesses();
        _self = new Peer(_clients);
        var id = "sw-backlog-" + Guid.NewGuid().ToString("N")[..8];
        _term = NewTerminal(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        });
        _term.AttachAndStartReading(null);
        _processes.SeedProcessForTest(_term);
        _token = ProcessTokens.Issue(id);
        _backlog = NewBacklog();
    }

    private ProcessRpcHandler NewProcesses()
    {
        var processes = new ProcessRpcHandler(new(), _clients) { ActivityClock = _time, HostCpuOverride = _ => _cpu };
        processes.OnlyWaits.Add(BookedRunWaits.All);
        return processes;
    }

    private ManagedProcess NewTerminal(ProcessModel model) =>
        new(model, _pty, onExited: (_, pid, _) => _backlog.OnExited(pid, 129), hasScreen: true) { ProcessTable = () => _waitsForRun ? s_waiting : s_agent, StatusClock = _time };

    private BacklogService NewBacklog()
    {
        var main = new BacklogMain(_time);
        var backlog = new BacklogService(new BacklogStore(Path.Combine(_folder, "backlog.db")), _time, maxRunning: 1)
        {
            NudgeOnChange = false,
            InstanceId = "statewalk-" + ++_servers,
            ProjectRoot = _ => _folder,
            IsLive = pid => _others.Contains(pid) || _processes.BacklogFactsOf(pid) is not null,
            FactsOf = _processes.BacklogFactsOf,
            // Its folder has no git, so no work of its can be left; what else keeps a session open is backlog-close's to say.
            Main = main, Branches = new BranchLedger(main, new BranchDrops(Path.Combine(_folder, "drops"), _time), _time),
            CloseFactsOf = _processes.CloseFactsOf, CloseTerminal = _processes.CloseFinishedAsync,
            AskAgent = (_, _, _) => { _reminders++; return Task.FromResult(true); },
        };
        backlog.Start = (item, _, _, _) =>
        {
            if (item.Id == _item) return Task.FromResult(BacklogStartResult.Started(_term.Model.Id));
            _others.Add("p-" + item.Id);
            return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
        };
        return backlog;
    }

    /// <summary>The next session server: it has what is on disk, and the terminal as this one describes it.</summary>
    private async Task<Reply?> RestartAsync()
    {
        HandedProcess? handed = null;
        if (_processes.TryGetLiveProcess(_term.Model.Id, out _))
        {
            if (!await _term.FreezeAsync(Waits.Bound)) return Reply.Fault("the terminal's read did not stop");
            handed = JsonSerializer.Deserialize<HandedProcess>(
                JsonSerializer.Serialize(_processes.DescribeForHandover(_term, -1, -1, screen: null), HandoverManifest.Json), HandoverManifest.Json);
            _processes.ForgetHandedOver(_term);
        }
        _backlog.Dispose();
        _processes = NewProcesses();
        if (handed is not null)
        {
            _term = NewTerminal(_term.Model);
            _term.RestoreActivity(handed.Activity, _time.GetUtcNow().UtcDateTime);
            _processes.AdoptHandedOver(_term, handed);
            if (_question is { } open) _question = _term.BeginUserWait(open.Thread, open.Evidence);
        }
        _backlog = NewBacklog();
        return null;
    }

    // Each item has a project of its own, so none waits for another's checkout.
    private string Queue(string title) => _backlog.Add(new BacklogService.AddRequest("folder:/" + title, title, BacklogAgents.Claude,
        "do it", title, null, BacklogPriority.Normal, null, null, null)).Item!.Id;

    public async Task<Reply?> StartAsync()
    {
        if (await PromptAsync() is { } refused)
            return Reply.Fault($"the fixture's UserPromptSubmit was refused: {refused.Code}");
        _item = Queue("first");
        await TickAsync();
        _next = Queue("behind");
        // Two looks, as any agent gets before its first command is through: its MCP server is seen to be idle.
        await PassAsync(TimeSpan.FromMinutes(1));
        _backlog.Runs(_term.Model.Id, "c-1");
        return _backlog.Store.Get(_item)?.State == BacklogStates.Running ? null : Reply.Fault("the fixture's item did not start");
    }

    private Task TickAsync() => _backlog.TickAsync(CancellationToken.None);

    public void Dispose()
    {
        ProcessTokens.Revoke(_term.Model.Id);
        try { _term.Dispose(); } catch (Exception) { }
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        _time.Advance(TimeSpan.FromMilliseconds(10));
        Reply? refused = null;
        switch (r.Action)
        {
            case "prompt":
                _waitsForRun = false;
                _term.WriteInput(Convert.ToBase64String("go on\r"u8), fromUser: true);
                refused = await PromptAsync();
                _reminders = 0;
                break;
            case "stopDone":
                if (_backlog.SetLanding(_item, BacklogLanding.Landed, _term.Model.Id) != BacklogService.Outcome.Done) return Reply.Fault("its word was not taken");
                refused = await StopAsync(Account("Merged and deployed."));
                break;
            case "stopSilent": refused = await StopAsync(Account("Merged and deployed.")); break;
            case "stopAsked": refused = await StopAsync(Account("Both versions work. Which one should I merge?")); break;
            case "stopBehind" or "stopElsewhere":
                _jobHere = r.Action == "stopBehind";
                refused = await StopAsync(Account("The suite runs in the background.", Shell()));
                break;
            case "stopWaiting":
                _waitsForRun = true;
                refused = await StopAsync(Account("The suite runs on buildhost1.", Shell()));
                break;
            case "stopWithHelper":
                _waitsForRun = true;
                refused = await StopAsync(Account("The suite runs on buildhost1.", Shell(),
                    new JsonObject { ["id"] = "a1", ["type"] = "subagent", ["status"] = "running", ["description"] = "review" }));
                break;
            case "waitInTurn":
                (_waitsForRun, _inTool) = (true, true);
                _toolCalls++;
                refused = await ToolAsync("PreToolUse");
                break;
            case "runEnds":
                _waitsForRun = false;
                refused = _inTool ? await ToolAsync("PostToolUse") : await PromptAsync();
                _inTool = false;
                break;
            case "jobComesHere":
                _jobHere = true;
                await PassAsync(TimeSpan.FromMinutes(1));
                break;
            case "askWhileBuilding":
                _jobHere = true;
                _question = _term.BeginUserWait("plan", "Waiting for your answer: Plan");
                break;
            case "answered":
                _term.EndUserWait(_question!, answered: true, _time.GetUtcNow().UtcDateTime);
                _question = null;
                _jobHere = false;
                break;
            case "closes":
                // Its slot can be free since an earlier rest: finished, it is after the grace.
                await PassAsync(BacklogService.IdleGrace + TimeSpan.FromSeconds(30));
                await _backlog.CloseFinishedAsync(CancellationToken.None);
                if (!await Waits.UntilAsync(() => _backlog.Store.Get(_item)?.State == BacklogStates.Finished)) return Reply.Fault("its session did not close");
                break;
            case "stopUnsaid": refused = await StopAsync(null); break;
            case "reminder": refused = await HookAsync("Notification", ActivityClassifier.Idle); break;
            case "helperBegins": refused = await HelperBeginsAsync(_time.GetUtcNow()); break;
            case "lateHelperStart": refused = await HelperBeginsAsync(_stoppedAt.AddMilliseconds(-5)); break;
            case "lateStop":
                refused = await HookAsync("Stop", ActivityClassifier.Idle, Account("Merged and deployed."), _promptedAt.AddMilliseconds(-5));
                break;
            case "minutesPassFree" or "minutesPassHeld": await PassAsync(TimeSpan.FromMinutes(5)); break;
            case "minutesPassSilent" or "minutesPassReminded": await PassAsync(TimeSpan.FromMinutes(5), look: true); break;
            case "quarterPassesAsked": await PassAsync(TimeSpan.FromMinutes(15)); break;
            case "landed" or "changedByHand":
                _backlog.Store.Put(_backlog.Store.Get(_item)! with { Landing = r.Action == "landed" ? BacklogLanding.Landed : null });
                break;
            case "restart": refused = await RestartAsync(); break;
            case "endsWhileHeld" or "endsWhileFree":
                _others.Remove("p-" + _next);
                _backlog.OnExited("p-" + _next, 0);
                _next = Queue("behind");
                break;
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        if (refused is not null) return refused;
        await TickAsync();
        return Reply.Done();
    }

    private async Task PassAsync(TimeSpan time, bool look = false)
    {
        var step = TimeSpan.FromSeconds(30);
        for (var passed = TimeSpan.Zero; passed < time; passed += step)
        {
            _time.Advance(step);
            if (_jobHere) _cpu += step;
            await TickAsync();
            if (look) await _backlog.CloseFinishedAsync(CancellationToken.None);
        }
    }

    private static JsonObject Account(string said, params JsonNode[] tasks) =>
        new() { ["tasks"] = new JsonArray(tasks), ["wakeups"] = 0, ["said"] = said };

    private static JsonObject Shell() => new() { ["id"] = "b1", ["type"] = "shell", ["status"] = "running", ["description"] = "suite" };

    private Task<Reply?> ToolAsync(string hook) => HookAsync(hook, ActivityClassifier.Working, more: a =>
    {
        a["toolUseId"] = "t" + _toolCalls;
        a["toolName"] = "Bash";
    });

    private Task<Reply?> PromptAsync()
    {
        _promptedAt = _time.GetUtcNow();
        return HookAsync("UserPromptSubmit", ActivityClassifier.Working);
    }

    private Task<Reply?> StopAsync(JsonObject? background)
    {
        _stoppedAt = _time.GetUtcNow();
        return HookAsync("Stop", ActivityClassifier.Idle, background);
    }

    private Task<Reply?> HelperBeginsAsync(DateTimeOffset fired) =>
        HookAsync("SubagentStart", null, fired: fired, more: a => (a["agentId"], a["agentType"]) = ("a2", "general-purpose"));

    private async Task<Reply?> HookAsync(string hook, string? state, JsonObject? background = null, DateTimeOffset? fired = null, Action<JsonObject>? more = null)
    {
        var args = new JsonObject
        {
            ["processId"] = _term.Model.Id, ["callerToken"] = _token, ["hook"] = ClaudeHookScope.Agent, ["event"] = hook,
            ["at"] = (fired ?? _time.GetUtcNow()).ToUnixTimeMilliseconds(),
        };
        if (state is not null) (args["state"], args["lifecycle"]) = (state, "hook:" + hook);
        if (background is not null) args["background"] = background;
        more?.Invoke(args);
        return Rpc.Refusal(await Rpc.CallAsync(_processes, _self, "process.reportActivity", args));
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Observe(machine));

    private Reply Observe(string machine)
    {
        var item = _backlog.Store.Get(_item);
        var closed = item is { State: BacklogStates.Finished, Close.Step: BacklogCloseStep.Closed };
        if (!closed && (item is not { State: BacklogStates.Running } || _processes.BacklogFactsOf(_term.Model.Id) is null))
            return Reply.Fault("the agent's terminal was closed, or its item ended, and nobody closed its session");
        var slot = _backlog.SlotOf(item!);
        var held = !closed && slot is not { Free: true };
        var started = _backlog.Store.Get(_next)?.State == BacklogStates.Running;
        if (_backlog.RunningCount != (held ? 1 : 0) + (started ? 1 : 0))
            return Reply.Fault($"{_backlog.RunningCount} counted, held {held}, next started {started}");
        return machine switch
        {
            "Turn" => closed ? Reply.Ok("Closed") : slot?.Kind switch
            {
                null => Reply.Ok("Working"),
                _ when _processes.BacklogFactsOf(_term.Model.Id) is { OnlyWaitsFor: not null } waits => Reply.Ok(waits.InBackground ? "WaitsForRun" : "WaitsInTurn"),
                _ when _processes.BacklogFactsOf(_term.Model.Id)!.Activity == "needs-input" => Reply.Ok("AsksAndBuilds"),
                // Its Stop said nothing of its subagents: the one that began still counts.
                _ when _processes.BacklogFactsOf(_term.Model.Id) is { Subtasks: > 0, WakeUps: null } => Reply.Ok("Unsaid"),
                _ when _processes.BacklogFactsOf(_term.Model.Id)!.Helpers => Reply.Ok("HelperWorks"),
                BacklogSlotKind.Done => Reply.Ok(BacklogClosingWord.IsGiven(item!) ? "Done" : "Silent"),
                BacklogSlotKind.Unsure => Reply.Ok("Unsaid"),
                _ => Reply.Ok(_processes.BacklogFactsOf(_term.Model.Id)!.InBackground ? _jobHere ? "Behind" : "Elsewhere" : "Asked"),
            },
            "Slot" => Reply.Ok(held ? "Held" : "Free"),
            "Word" => item!.Silence is { } silence && silence.Reminders != _reminders ? Reply.Fault($"{silence.Reminders} reminders on record, {_reminders} sent")
                : Reply.Ok(item.Silence?.Reminders switch { null => "None", 1 => "Once", _ => "Twice" }),
            "Helper" => Reply.Ok(!closed && _term.RestAccount.Subagents > 0 ? "Begun" : "None"),
            "Run" => Reply.Ok(_waitsForRun ? "Goes" : "None"),
            "Work" => Reply.Ok((closed ? item!.Landing == BacklogLanding.Landed : item!.IsFreed) ? "OnMain" : "Open"),
            "Next" => Reply.Ok(started ? "Started" : "Queued"),
            _ => Reply.Unsupported($"no observation for {machine}"),
        };
    }
}
