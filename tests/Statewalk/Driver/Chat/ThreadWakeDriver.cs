using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.PtyHost;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/thread-wake.kdl against a ProcessRpcHandler, a real session manager whose Claude CLIs are <see cref="FeedPty"/>s, and the
/// BacklogService that counts its threads, with one slot, wired as the daemon wires them. The thread rests already (its record is put in
/// ClaudeThreadRests, as RestThreadAsync leaves it). Another agent has the slot whenever the thread is to ask for it, so it always waits first.
///
/// Bindings:
///   message             process.queue {op: add}
///   resume              process.queue {op: resume}; after a removal the user writes something first, which must start nothing
///   remove, remove-after-resume   process.queue {op: remove}, of all that waits
///   picked              process.claudeResume of the thread's conversation, from another chat
///   room                the other agent gives its slot back; the start is held where it books room
///   spawn               its booking is answered; the start is held where the session manager makes the CLI
///   held-back           the same answer, on a server that ends
///   start               the CLI is made, and answers initialize
///   fail                the CLI is made, and ends when it is first spoken to
///   lose-the-answer     making it throws PtyHostSpawnUnsureException, as a PTY host that does not answer does
///   stop                BacklogService.ServerEnds, which the daemon answers from IsEnding
/// The daemon takes every op on a queue; one that leaves the thread where it was is answered as refused.
/// Observed: the record of the rest and what the chat's queue says, against where the start is held (Thread); the backlog's count (Slot); the
/// doubt the record keeps (Earlier); and every CLI made, by the chat it was made for (Beside).
/// </summary>
sealed class ThreadWakeDriver : IScenarioDriver
{
    public const string Fixture = "one-resting-thread";

    private const string Other = "another-agent", Program = "/stubbed/claude";
    private const string Conversation = "0f8fad5b-d9cb-469f-a165-70867728950e";

    // One for the run, as in ClaudeResumeListDriver: it takes seconds to build and no scenario here uses its shell.
    private static readonly Lazy<SessionManagerInstance> s_manager = new(() =>
        new SessionManagerInstance("sm-statewalk-wake", "statewalk") { JobControlBash = () => null });

    private readonly string _chat = "sw-wake-" + Guid.NewGuid().ToString("N");
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly SessionManagerInstance _manager = s_manager.Value;
    private readonly TranscriptStore _store;
    private readonly BacklogService _backlog;
    private readonly HeldBooking _slots;
    private readonly ProcessRpcHandler _processes;
    private readonly Peer _window;
    private readonly string _folder;
    /// <summary>Every CLI that was made, and the chat it was made for.</summary>
    private readonly ConcurrentQueue<(FeedPty Cli, string? Chat)> _made = new();
    /// <summary>What the daemon began because a slot came back.</summary>
    private readonly ConcurrentQueue<Task> _looks = new();
    /// <summary>The thread's CLI, asked for and not made yet.</summary>
    private volatile TaskCompletionSource<IPtyConnection>? _making;
    private volatile bool _ending;
    private bool _otherHasSlot;
    /// <summary>The answer of a start was lost.</summary>
    private bool _lost;
    private int _written;

    public ThreadWakeDriver(string directory)
    {
        _store = new TranscriptStore(Path.Combine(directory, "transcripts"));
        _manager.Transcripts = _store;
        _folder = Directory.CreateDirectory(Path.Combine(directory, "app")).FullName;
        // As Claude Code keeps it: a resume list that took it for closed would find it, and start on it.
        var projects = Path.Combine(directory, "projects");
        var kept = Directory.CreateDirectory(Path.Combine(projects, ClaudeSessionDirectory.Encode(_folder))).FullName;
        File.WriteAllText(Path.Combine(kept, Conversation + ".jsonl"), JsonSerializer.Serialize(new
        {
            type = "user", isSidechain = false, sessionId = Conversation, cwd = _folder, message = new { role = "user", content = "hello" },
        }) + "\n");

        _backlog = new BacklogService(new BacklogStore(Path.Combine(directory, "backlog.db")), _time, maxRunning: 1)
        {
            NudgeOnChange = false, ServerEnds = () => _ending,
        };
        _slots = new HeldBooking(_backlog);
        var managers = new ConcurrentDictionary<string, SessionManagerInstance> { [_manager.Id] = _manager };
        _processes = new ProcessRpcHandler(managers, _clients, _store)
        {
            ActivityClock = _time, ThreadRestClock = _time, ThreadSlots = _slots, ClaudeProjectsRoot = () => projects,
        };
        _backlog.RoomChanged = () => _looks.Enqueue(Task.Run(_processes.RetryWaitingThreads));
        _window = new Peer(_clients);
        _window.Client.TryDeclareWindow();
        _manager.SpawnPipesAsync = (_, _, _, env, _) =>
        {
            var chat = env?[SessionManagerInstance.ProcessIdEnvVar];
            if (chat == _chat) return (_making = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            var beside = new FeedPty();
            _made.Enqueue((beside, chat));
            return Task.FromResult<IPtyConnection>(beside);
        };
    }

    public Task<Reply?> StartAsync()
    {
        var record = new ClaudeRestRecord
        {
            ChatId = _chat, SessionId = Conversation, SessionManagerId = _manager.Id, Cwd = _folder, Settings = new ClaudeChatSettings(),
            Argv = [Program, "-p", "--input-format", "stream-json", "--output-format", "stream-json"], HolderClientId = _window.Client.Id,
        };
        var rests = _processes.ThreadRestsForTest;
        return Task.FromResult(rests.TryBegin(record) && rests.TryMove(_chat, ClaudeRestPhase.Stopping, ClaudeRestPhase.Resting)
            ? null : Reply.Fault("the thread does not rest"));
    }

    public void Dispose()
    {
        // The manager outlives the scenario, and makes one process at a time: a start that is held ends first.
        // Wherever it is: a daemon without its second look goes from the one hold to the next.
        _ending = true;
        foreach (var (cli, _) in _made) cli.Dispose();
        if (!Waits.UntilAsync(() =>
            {
                _slots.Answer();
                _making?.TrySetException(new InvalidOperationException("the scenario is over"));
                return _processes.ThreadRestsForTest.PhaseOf(_chat) != ClaudeRestPhase.Waking;
            }).GetAwaiter().GetResult())
            Console.Error.WriteLine("thread-wake: a start outlived its scenario");
        foreach (var process in _manager.GetAllProcesses())
            try { process.Dispose(); } catch (Exception) { }
        _manager.Transcripts = null;
        _processes.DisposeChatQueue();
        _backlog.Dispose();
        _store.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        if (r.Action == "stop")
        {
            _ending = true;
            return Reply.Done();
        }
        if (r.Action == "picked") return await PickAsync();

        var before = Thread();
        Reply? refused = null;
        switch (r.Action)
        {
            case "message":
                TakeOtherSlot();
                refused = await WriteAsync();
                break;
            case "resume":
                TakeOtherSlot();
                if (before == "Unsure" && Queued().Count == 0)
                {
                    refused = await WriteAsync();
                    await SettleAsync();
                    if (refused is null && Thread() != before) return Reply.Refused("started-unasked", $"what the user wrote before Resume made the thread {Thread()}");
                }
                refused ??= await QueueAsync("resume");
                break;
            case "remove" or "remove-after-resume":
                foreach (var id in Queued()) refused ??= await QueueAsync("remove", itemId: id);
                break;
            case "room":
                if (_otherHasSlot) _backlog.Free(Other);
                else _processes.RetryWaitingThreads();
                _otherHasSlot = false;
                break;
            case "spawn" or "held-back":
                if (!_slots.Answer()) return Reply.Refused("nothing-booked", "no start waits for its booking");
                break;
            case "start" or "fail" or "lose-the-answer":
                if (_making is not { } making) return Reply.Refused("nothing-starts", "no CLI is being made");
                _making = null;
                if (r.Action == "lose-the-answer")
                {
                    _lost = true;
                    making.SetException(new PtyHostSpawnUnsureException(new TimeoutException()));
                    break;
                }
                var cli = new FeedPty();
                cli.OnTyped = r.Action == "start" ? text => Answer(cli, text) : _ => cli.Kill();
                _made.Enqueue((cli, _chat));
                making.SetResult(cli);
                break;
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        await SettleAsync();
        return refused ?? (Thread() == before ? Reply.Refused("no-change", $"the thread stays {before}") : Reply.Done());
    }

    /// <summary>The slot is another agent's when the thread asks for one. On a server that ends nobody gets it, nor needs to.</summary>
    private void TakeOtherSlot()
    {
        if (_backlog.ThreadCount == 0) _otherHasSlot = _backlog.TryTake(Other) is null;
    }

    private Task<Reply?> WriteAsync() => QueueAsync("add", text: $"message {++_written}");

    private async Task<Reply?> QueueAsync(string op, string? text = null, string? itemId = null) =>
        Rpc.Refusal(await Rpc.CallAsync(_processes, _window, "process.queue",
            new JsonObject { ["processId"] = _chat, ["op"] = op, ["text"] = text, ["itemId"] = itemId }));

    private List<string> Queued() => [.. _processes.ChatQueueForTest.Snapshot(_chat).Items.Select(i => (string)i["id"]!)];

    private async Task<Reply> PickAsync()
    {
        var made = _made.Count;
        var asked = Rpc.CallAsync(_processes, _window, "process.claudeResume", new JsonObject
        {
            ["sessionManagerId"] = _manager.Id, ["sessionId"] = Conversation, ["command"] = Program, ["cwd"] = _folder,
            ["args"] = new JsonArray("--input-format", "stream-json", "--output-format", "stream-json"),
        });
        // One that starts a CLI is answered only once that has answered: what is observed then says that there is one.
        if (!await Waits.UntilAsync(() => asked.IsCompleted || _made.Count > made)) return Reply.Fault("the resume list was not answered");
        if (!asked.IsCompleted) return Reply.Done();
        var frame = await asked;
        if (Rpc.Refusal(frame) is { } refused) return refused;
        var result = frame.GetProperty("result");
        return result.GetProperty("status").GetString() == "elsewhere" && result.GetProperty("processId").GetString() == _chat
            ? Reply.Done() : Reply.Fault($"the user is not taken to the thread: {result}");
    }

    /// <summary>The CLI answers the daemon's first request, as Claude Code does.</summary>
    private static void Answer(FeedPty cli, string typed)
    {
        foreach (var line in typed.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var asked = JsonDocument.Parse(line);
            if (!asked.RootElement.TryGetProperty("request_id", out var id)) continue;
            cli.Feed(JsonSerializer.Serialize(new
            {
                type = "control_response", response = new { subtype = "success", request_id = id.GetString(), response = new { } },
            }) + "\n");
        }
    }

    /// <summary>
    /// Waits for the end of what the step began: no start is between two of the places it is held at, and the chat has said why its
    /// messages wait or its CLI has the first. When that never comes, what is observed says so.
    /// </summary>
    private Task SettleAsync() => Waits.UntilAsync(() =>
    {
        while (_looks.TryPeek(out var look) && look.IsCompleted) _looks.TryDequeue(out _);
        return _looks.IsEmpty && _processes.ThreadRestsForTest.PhaseOf(_chat) switch
        {
            null => HasItsMessage(),
            ClaudeRestPhase.Waking => IsHeld,
            _ => SaysWhy(),
        };
    });

    private bool IsHeld => _slots.IsBooking || _making is not null;

    private bool HasItsMessage() => _made.Any(m => m.Chat == _chat && !m.Cli.Ended && m.Cli.Typed.Contains("\"type\":\"user\"", StringComparison.Ordinal));

    private bool SaysWhy()
    {
        var queue = _processes.ChatQueueForTest.Snapshot(_chat);
        return queue.Items.Count == 0 || queue.Paused == _processes.ThreadRestsForTest.HoldText(_chat);
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Thread" => Reply.Ok(Thread()),
        "Server" => Reply.Ok(_slots.NothingStarts is null ? "Serving" : "Ending"),
        "Earlier" => Reply.Ok(Earlier()),
        "Slot" => Reply.Ok((_backlog.ThreadCount - (_otherHasSlot ? 1 : 0)) switch { 0 => "Free", 1 => "Held", var n => $"{n} slots" }),
        "Beside" => Reply.Ok(_made.Any(m => m.Chat != _chat) ? "Started" : "None"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private string Thread()
    {
        var running = _made.Count(m => m.Chat == _chat && !m.Cli.Ended);
        if (_processes.ThreadRestsForTest.Get(_chat) is not { } rest)
            return running != 1 ? $"awake with {running} CLIs" : HasItsMessage() ? "Awake" : "awake, without its message";
        if (running > 0) return $"{rest.Phase} with {running} CLIs";
        if (rest.Phase == ClaudeRestPhase.Waking)
            return _slots.IsBooking ? "Booked" : _making is null ? "it counts as starting, and nothing starts it" : _ending ? "CutOff" : "Waking";
        if (!SaysWhy()) return $"it says: {_processes.ChatQueueForTest.Snapshot(_chat).Paused ?? "nothing"}";
        return rest switch
        {
            { Error: ChatQueuePauses.WakeUnsure } => "Unsure",
            { Error: ChatQueuePauses.WakeFailed } => "Failed",
            { Error: { } other } => $"failed: {other}",
            { Waiting: not null } => "Waiting",
            _ => "Resting",
        };
    }

    /// <summary>The record keeps the doubt until the CLI the user asked for is there; while that is being made, it was asked for.</summary>
    private string Earlier()
    {
        if (_processes.ThreadRestsForTest.Get(_chat) is not { Unsure: true } rest) return _lost ? "Accepted" : "None";
        return _making is not null ? "Accepted" : rest.Error == ChatQueuePauses.WakeUnsure ? "Maybe" : "Resumed";
    }

    /// <summary>The backlog's count of slots; a start that has its slot is held where it books room for its CLI.</summary>
    private sealed class HeldBooking(BacklogService backlog) : ForwardedSlots(backlog)
    {
        private TaskCompletionSource? _booking;

        public bool IsBooking => Volatile.Read(ref _booking) is not null;

        /// <summary>Lets the start go on; false when none is held.</summary>
        public bool Answer() => Interlocked.Exchange(ref _booking, null)?.TrySetResult() ?? false;

        public override async Task<IBacklogGrant?> BookAsync(CancellationToken ct)
        {
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _booking, held);
            await held.Task;
            return await base.BookAsync(ct);
        }
    }
}
