using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/thread-says-why.kdl against a ProcessRpcHandler and the BacklogService that counts its threads, with one slot, which another
/// agent has. The thread rests already (its record is put in ClaudeThreadRests, as RestThreadAsync leaves it), and the window that shows
/// it queues a message with <c>process.queue {op: add}</c>. No CLI is started: a start that has room is held where it books it.
///
/// Every announcement is made under the gate of the chat's queue. The driver has that gate from the moment the first wait is decided, and
/// lets go of it for one turn at a time, so what the daemon has to say is said when the scenario says so. The gate serves in order of
/// asking: once the driver has it again, all that was to be said by then is said.
///
/// Bindings:
///   ask                 ProcessRpcHandler.RetryWaitingThreads, what a slot given back and the timer both call; held as it asks for its slot
///   noRoom              its question is let through to the count while the other agent has the slot
///   room                the same, once the other agent's slot is given back
///   say, sayStarted     one turn of the gate, with nothing said about the wait yet
///   startAfterWhy       one turn of the gate, after the chat said why it waits
/// Observed: the phase of the rest, against what holds the start (Thread); the process.queue notifications the window was sent since the
/// wait was decided (Line).
/// </summary>
sealed class ThreadSaysWhyDriver : IScenarioDriver
{
    public const string Fixture = "a-resting-thread-without-room";

    private const string Chat = "sw-resting-thread", Other = "another-agent", Manager = "sm-statewalk-says-why";
    private const string Conversation = "0f8fad5b-d9cb-469f-a165-70867728950e";
    private const string Asks = "asks for its slot";

    // One for the run, as in ClaudeResumeListDriver: it takes seconds to build and no scenario here uses its shell.
    private static readonly Lazy<SessionManagerInstance> s_manager = new(() => new SessionManagerInstance(Manager, "statewalk") { JobControlBash = () => null });

    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly SeamControl _seams = new();
    private readonly TranscriptStore _store;
    private readonly BacklogService _backlog;
    private readonly HeldSlots _slots;
    private readonly ProcessRpcHandler _processes;
    private readonly Peer _window;

    /// <summary>The driver's hold of the gate, or its place in the line for it.</summary>
    private GateHold? _gate;
    /// <summary>How many announcements the window had when the wait was decided.</summary>
    private int _before;
    private int _asked;
    private (string Actor, Task Work)? _asking;

    public ThreadSaysWhyDriver(string directory)
    {
        Directory.CreateDirectory(directory);
        _store = new TranscriptStore(Path.Combine(directory, "transcripts"));
        _backlog = new BacklogService(new BacklogStore(Path.Combine(directory, "backlog.db")), _time, maxRunning: 1) { NudgeOnChange = false };
        _slots = new HeldSlots(_backlog) { Asking = () => _seams.Reach(Asks), FirstRefused = HoldTheWords };
        var managers = new ConcurrentDictionary<string, SessionManagerInstance> { [Manager] = s_manager.Value };
        _processes = new ProcessRpcHandler(managers, _clients, _store) { ActivityClock = _time, ThreadRestClock = _time, ThreadSlots = _slots };
        _window = new Peer(_clients);
        _window.Client.TryDeclareWindow();
    }

    public async Task<Reply?> StartAsync()
    {
        if (_backlog.TryTake(Other) is { } full) return Reply.Fault($"the other agent has no slot: {full}");
        var rests = _processes.ThreadRestsForTest;
        var record = new ClaudeRestRecord
        {
            ChatId = Chat, SessionId = Conversation, SessionManagerId = Manager, Cwd = null, Settings = new ClaudeChatSettings(),
            Argv = ["claude", "-p", "--input-format", "stream-json", "--output-format", "stream-json"], HolderClientId = _window.Client.Id,
        };
        if (!rests.TryBegin(record) || !rests.TryMove(Chat, ClaudeRestPhase.Stopping, ClaudeRestPhase.Resting))
            return Reply.Fault("the thread does not rest");
        if (Rpc.Refusal(await Rpc.CallAsync(_processes, _window, "process.queue",
                new JsonObject { ["processId"] = Chat, ["op"] = "add", ["text"] = "one thing more" })) is { } refused)
            return Reply.Fault($"the message was not queued: {refused.Message}");
        return _slots.Why is null ? Reply.Fault("the message did not make the thread wait for room") : null;
    }

    /// <summary>The wait is decided and its words are still to come: the message is in the queue by now, whose gate is free.</summary>
    private void HoldTheWords()
    {
        _gate = new GateHold(_seams);
        // On a thread of its own, since a gate that is free holds the one that takes it.
        _ = Task.Run(() => _gate.TakeAsync(_processes.ChatQueueForTest));
        _gate.Has.Wait(Waits.Bound);
        _before = Said().Count;
    }

    public void Dispose()
    {
        _seams.Dispose();
        _gate?.LetGo();
        _processes.DisposeChatQueue();
        _backlog.Dispose();
        _store.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "ask":
            {
                // A name of its own: an earlier one that still asks is not taken for this one.
                var actor = $"ask {++_asked}";
                _seams.Arm(actor, Asks);
                var work = SeamControl.Start(actor, () =>
                {
                    _processes.RetryWaitingThreads();
                    return Task.CompletedTask;
                });
                await _seams.ParkedOrEndedAsync(actor, work);
                if (_seams.ParkedAt(actor) is null)
                {
                    await work;
                    return Reply.Refused("does-not-wait", "the chat did not ask for a slot");
                }
                _asking = (actor, work);
                return Reply.Done();
            }
            case "noRoom" or "room":
            {
                if (_asking is not { } asking) return Reply.Refused("does-not-ask", "the chat is not asking for a slot");
                if (r.Action == "room") _backlog.Free(Other);
                _asking = null;
                _seams.Go(asking.Actor);
                await asking.Work.WaitAsync(Waits.Bound);
                // Still no room is no news. What it wrongly has to say would else wait for the gate unseen.
                if (r.Action == "noRoom" && Line() != "Unsaid") await TurnGateAsync();
                return Reply.Done();
            }
            case "say" or "sayStarted" or "startAfterWhy":
            {
                // One gate lets out whatever is next, so the step must name what that is: the chat's first words, or its start over them.
                var spoke = Line() != "Unsaid";
                if (r.Action == "startAfterWhy" ? !spoke : spoke && Phase() == "Started")
                    return Reply.Refused("other-words-are-next", "that is not what the chat says next");
                return await TurnGateAsync() > 0 ? Reply.Done() : Reply.Refused("nothing-to-say", "the chat has nothing to announce");
            }
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Thread" => Reply.Ok(Phase()),
        "Line" => Reply.Ok(Line()),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private string Phase() => _processes.ThreadRestsForTest.PhaseOf(Chat) switch
    {
        ClaudeRestPhase.Resting => _asking is null ? "Waiting" : "it asks for room, and counts as at rest",
        ClaudeRestPhase.Waking when _asking is not null => "Asking",
        // Its start is told to the window at once, ahead of the queue's words.
        ClaudeRestPhase.Waking when _window.Told("process.rest") is { } rest
            && rest.GetProperty("params").GetProperty("state").GetString() == "waking" => "Started",
        ClaudeRestPhase.Waking => "it counts as starting, and nothing starts it",
        var other => $"{other?.ToString() ?? "no"} rest",
    };

    private string Line()
    {
        var said = Said().Skip(_before).ToList();
        if (said.Count == 0) return "Unsaid";
        if (said[^1] == ChatQueuePauses.Resting) return "Resting";
        if (said[^1] != _slots.Why) return $"paused: {said[^1] ?? "nothing"}";
        return said.Count == 1 ? "Why" : $"why it waits, said {said.Count} times";
    }

    /// <summary>What each process.queue notification to the window gave as the reason of the pause.</summary>
    private List<string?> Said() => _window.Notices.Where(n => n.GetProperty("method").GetString() == "process.queue")
        .Select(n => n.GetProperty("params").GetProperty("queue").GetProperty("paused").GetString()).ToList();

    /// <summary>Lets go of the gate until all that waits for it now is said; how much that was.</summary>
    private async Task<int> TurnGateAsync()
    {
        var (before, now) = (Said().Count, _gate!);
        _gate = new GateHold(_seams);
        _ = _gate.TakeAsync(_processes.ChatQueueForTest);
        now.LetGo();
        await _gate.Has.WaitAsync(Waits.Bound);
        return Said().Count - before;
    }

    /// <summary>One hold of the gate of the chat's queue. It gives the queue no reason to pause, so it changes and announces nothing.</summary>
    private sealed class GateHold(SeamControl seams)
    {
        private readonly ManualResetEventSlim _go = new(false);
        private readonly TaskCompletionSource _has = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Over when the gate is had.</summary>
        public Task Has => _has.Task;

        /// <summary>Its place in the line is taken when this returns; over when the gate is let go.</summary>
        public Task TakeAsync(ChatQueueService queue) => queue.HoldAsync(Chat, () =>
        {
            _has.TrySetResult();
            seams.Hold(_go, "the gate of the chat's queue");
            return null;
        });

        public void LetGo() => _go.Set();
    }

    /// <summary>The backlog's count of slots, held where a chat asks it for one. What it answers is its own.</summary>
    private sealed class HeldSlots(BacklogService backlog) : IThreadSlots
    {
        private readonly IThreadSlots _slots = backlog;

        public required Action Asking { get; init; }
        /// <summary>Called when there is no slot for the first time.</summary>
        public required Action FirstRefused { get; init; }
        /// <summary>Why there was none then.</summary>
        public string? Why { get; private set; }

        public string? TryTake(string key)
        {
            Asking();
            var why = _slots.TryTake(key);
            if (why is null || Why is not null) return why;
            Why = why;
            FirstRefused();
            return why;
        }

        /// <summary>The start gets no further: no CLI is made.</summary>
        public Task<IBacklogGrant?> BookAsync(CancellationToken ct) => new TaskCompletionSource<IBacklogGrant?>().Task;

        public string? NothingStarts => _slots.NothingStarts;
        public void Hold(string processId) => _slots.Hold(processId);
        public void HandOver(string key, string processId) => _slots.HandOver(key, processId);
        public void Free(string key) => _slots.Free(key);
        public void KeepLive(Func<string, bool> lives) => _slots.KeepLive(lives);
        public BacklogSlot? RestOf(string processId) => _slots.RestOf(processId);
        public void KeepRest(string processId, BacklogSlot? slot) => _slots.KeepRest(processId, slot);
        public bool KeepsRest(string processId) => _slots.KeepsRest(processId);
        public Task ServingAsync(CancellationToken ct) => _slots.ServingAsync(ct);
    }
}
