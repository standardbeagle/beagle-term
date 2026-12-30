using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.LiveUpgrade;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/thread-slot.kdl against a ProcessRpcHandler and the BacklogService that counts its threads, wired as the daemon wires them,
/// over one backlog.db and one transcript store. The thread's CLI is a <see cref="FeedPty"/> that prints nothing: its state is its
/// hooks', and the chat it came from lists it in the store. Handler and terminal read one test clock.
///
/// Bindings (what <c>bctl activity hook</c> sends, with the terminal's own token), each followed by one look at the threads:
///   prompt                    process.reportActivity {state: working, lifecycle: hook:UserPromptSubmit}
///   stopDone / Asked / Behind {state: idle, lifecycle: hook:Stop, background {tasks, wakeups: 0, said}}
///   stopCarded                stopDone's report, with a post of its open (ProcessRpcHandler.HasOpenQuestion)
///   stopElsewhere             stopBehind's report, of a job whose processes use nothing of this host
///   stopUnsaid                the same without background
///   halfTheGrace, restOfTheGrace   the test clock moves on by half of what the rest keeps the slot, with looks in between
///   timePassesHeld            twenty minutes; a job on this host uses a whole core meanwhile
///   ends                      ProcessRpcHandler.OnProcessExited
///   restart, restartAfterWork a second handler and service over the same files, given the terminal by its description in a manifest
///                             (ProcessRpcHandler.DescribeForHandover, through JSON); after work it has used a core for a minute
///   workedUnderOlder          a server without a count of threads in between, in which it is prompted and its turn is cut off (StopFailure)
///   crash, looksWithoutIt, takenOver   the same, with the terminal given to the second handler only at takenOver
/// After a takeover nothing looks but what the daemon does itself then (ProcessRpcHandler.LookAtThreads).
/// Observed: what is kept of the thread's rest (BacklogService.RestOf), against the count (BacklogService.ThreadCount).
/// </summary>
sealed class ThreadSlotDriver : IScenarioDriver
{
    public const string Fixture = "chat-thread-slot";

    private const string Manager = "sm-statewalk";
    private static readonly TimeSpan Look = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly Peer _self;
    private readonly FeedPty _pty = new(pid: 1) { SupportsCancellableRead = true };
    private readonly string _id = "sw-thread-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _token;
    private readonly string _folder;
    private readonly TranscriptStore _store;
    /// <summary>The session server: its terminals and its count. A restart replaces both, and the terminal's own object.</summary>
    private ProcessRpcHandler _processes = null!;
    private BacklogService _slots = null!;
    private ManagedProcess _thread;
    /// <summary>The terminal while no server has it.</summary>
    private HandedProcess? _left;
    private bool _ended, _carded, _jobHere;
    private TimeSpan _cpu;

    public ThreadSlotDriver(string directory)
    {
        _folder = Directory.CreateDirectory(directory).FullName;
        _store = new TranscriptStore(Path.Combine(_folder, "transcripts"));
        _self = new Peer(_clients);
        _token = ProcessTokens.Issue(_id);
        _thread = NewThread();
    }

    public async Task<Reply?> StartAsync()
    {
        await new ChatThreadStore(_store).SaveAsync("chat", [new ChatThread("m1", "something else", _id, _folder, "thread", 0, 0)]);
        NewServer();
        TakeOver(Described());
        return await PromptAsync() is { } refused ? Reply.Fault($"the fixture's UserPromptSubmit was refused: {refused.Code}") : null;
    }

    private ManagedProcess NewThread() => new(new ProcessModel
    {
        Id = _id, SessionManagerId = Manager, Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
        StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
    }, _pty, onExited: (_, _, _) => { }, hasScreen: false) { StatusClock = _time };

    private void NewServer()
    {
        _slots?.Dispose();
        _processes?.DisposeChatQueue();
        _processes = new ProcessRpcHandler(new(), _clients, _store)
        {
            ActivityClock = _time, HostCpuOverride = _ => _cpu, HasOpenQuestion = _ => _carded,
        };
        _slots = new BacklogService(new BacklogStore(Path.Combine(_folder, "backlog.db")), _time, maxRunning: 5) { NudgeOnChange = false };
        _processes.ThreadSlots = _slots;
        _slots.RecountThreads = _processes.LookAtThreads;
    }

    private HandedProcess Described() => JsonSerializer.Deserialize<HandedProcess>(
        JsonSerializer.Serialize(_processes.DescribeForHandover(_thread, -1, -1, screen: null), HandoverManifest.Json), HandoverManifest.Json)!;

    /// <summary>The server goes, and leaves the terminal with nobody.</summary>
    private async Task<Reply?> LeaveAsync()
    {
        if (_ended) return null;
        if (!await _thread.FreezeAsync(Waits.Bound)) return Reply.Fault("the terminal's read did not stop");
        _left = Described();
        _processes.ForgetHandedOver(_thread);
        return null;
    }

    /// <summary>What SessionServer.AdoptHandover does with the terminal.</summary>
    private void TakeOver(HandedProcess handed)
    {
        _left = null;
        _thread = NewThread();
        _thread.RestoreActivity(handed.Activity, _time.GetUtcNow().UtcDateTime);
        _processes.AdoptHandedOver(_thread, handed);
        _processes.LookAtThreads();
    }

    public void Dispose()
    {
        ProcessTokens.Revoke(_id);
        try { _thread.Dispose(); } catch (Exception) { }
        _slots?.Dispose();
        _processes?.DisposeChatQueue();
        _store.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        _time.Advance(TimeSpan.FromMilliseconds(10));
        Reply? refused = null;
        switch (r.Action)
        {
            case "prompt":
                (_carded, _jobHere) = (false, false);
                refused = await PromptAsync();
                break;
            case "stopDone": refused = await StopAsync(Account("Merged and deployed.")); break;
            case "stopAsked": refused = await StopAsync(Account("Both versions work. Which one should I merge?")); break;
            case "stopCarded":
                _carded = true;
                refused = await StopAsync(Account("The plan is posted."));
                break;
            case "stopBehind" or "stopElsewhere":
                _jobHere = r.Action == "stopBehind";
                refused = await StopAsync(Account("The suite runs in the background.",
                    new JsonObject { ["id"] = "b1", ["type"] = "shell", ["status"] = "running", ["description"] = "suite" }));
                break;
            case "stopUnsaid": refused = await StopAsync(null); break;
            case "halfTheGrace": await PassAsync(Grace() / 2); break;
            // One look more: a quiet host is told by two.
            case "restOfTheGrace": await PassAsync(Grace() / 2 + Look); break;
            case "timePassesHeld": await PassAsync(TimeSpan.FromMinutes(20)); break;
            case "ends":
                _ended = true;
                _processes.OnProcessExited(Manager, _id, 0);
                break;
            case "restart" or "restartAfterWork" or "crash":
                if (await LeaveAsync() is { } fault) return fault;
                if (r.Action == "restartAfterWork")
                {
                    _jobHere = true;
                    _time.Advance(TimeSpan.FromMinutes(1));
                    _cpu += TimeSpan.FromMinutes(1);
                }
                NewServer();
                if (r.Action != "crash" && _left is { } handed) TakeOver(handed);
                return Reply.Done();
            case "workedUnderOlder":
                if (await LeaveAsync() is { } stuck) return stuck;
                NewServer();
                _processes.ThreadSlots = null; // as an older build, it hands on no word about the slot
                TakeOver(_left!);
                (_carded, _jobHere) = (false, false);
                if ((await PromptAsync() ?? await HookAsync("StopFailure", ActivityClassifier.Idle)) is { } unheard) return unheard;
                if (await LeaveAsync() is { } stuckAgain) return stuckAgain;
                NewServer();
                TakeOver(_left!);
                return Reply.Done();
            case "looksWithoutIt":
                for (var i = 0; i < 3; i++) await LookAsync();
                return Reply.Done();
            case "takenOver":
                TakeOver(_left!);
                return Reply.Done();
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        if (refused is not null) return refused;
        await _processes.TickThreadRestsAsync();
        return Reply.Done();
    }

    private async Task LookAsync()
    {
        _time.Advance(Look);
        if (_jobHere) _cpu += Look;
        await _processes.TickThreadRestsAsync();
    }

    private async Task PassAsync(TimeSpan time)
    {
        for (var passed = TimeSpan.Zero; passed < time; passed += Look) await LookAsync();
    }

    /// <summary>How long a rest like the kept one keeps its slot (docs/design/chat-threads.md §3.8).</summary>
    private TimeSpan Grace() => _slots.RestOf(_id) switch
    {
        { Kind: BacklogSlotKind.Done } => _processes.ThreadRestAfter,
        { Asks: true } => BacklogSlot.AnswerGrace,
        _ => BacklogSlot.QuietGrace,
    };

    private static JsonObject Account(string said, params JsonNode[] tasks) =>
        new() { ["tasks"] = new JsonArray(tasks), ["wakeups"] = 0, ["said"] = said };

    private Task<Reply?> PromptAsync() => HookAsync("UserPromptSubmit", ActivityClassifier.Working);

    private Task<Reply?> StopAsync(JsonObject? background) => HookAsync("Stop", ActivityClassifier.Idle, background);

    private async Task<Reply?> HookAsync(string hook, string state, JsonObject? background = null)
    {
        var args = new JsonObject
        {
            ["processId"] = _id, ["callerToken"] = _token, ["hook"] = ClaudeHookScope.Agent, ["event"] = hook,
            ["state"] = state, ["lifecycle"] = "hook:" + hook, ["at"] = _time.GetUtcNow().ToUnixTimeMilliseconds(),
        };
        if (background is not null) args["background"] = background;
        return Rpc.Refusal(await Rpc.CallAsync(_processes, _self, "process.reportActivity", args));
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Observe(machine));

    private Reply Observe(string machine)
    {
        var here = _processes.TryGetLiveProcess(_id, out _);
        var rest = _slots.RestOf(_id);
        var counted = here && rest is not { Free: true } ? 1 : 0;
        if (_slots.ThreadCount != counted) return Reply.Fault($"{_slots.ThreadCount} counted, not {counted}: kept is {rest?.ToString() ?? "nothing"}");
        return machine switch
        {
            "Turn" => Reply.Ok(_ended && !here ? "Ended" : rest switch
            {
                null => "Working",
                { Kind: BacklogSlotKind.Done } => "Done",
                { Kind: BacklogSlotKind.Unsure } => "Unsaid",
                { Asks: true } => _carded ? "Carded" : "Asked",
                _ => _jobHere ? "Behind" : "Elsewhere",
            }),
            "Slot" => Reply.Ok(_ended ? rest is null ? "None" : "Kept" : rest switch
            {
                { Free: true } => "Free",
                { Kind: not BacklogSlotKind.Unsure } when !_jobHere && _time.GetUtcNow().UtcDateTime - rest.SeenAt >= Grace() / 2 => "Half",
                _ => "Held",
            }),
            "Server" => Reply.Ok(here || _ended ? "Serves" : "Without"),
            _ => Reply.Unsupported($"no observation for {machine}"),
        };
    }
}
