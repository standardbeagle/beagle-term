using BeagleTerm.Agents;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.StateSummary;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/chat-auto-move-race.kdl against a ChatQueueService and a ThreadJudge, in a project that moves separate work by
/// itself. The model, the agent, the folders and the project's choice are the driver's.
///
/// Bindings:
///   judgeAnswers              the model answers, and the answer is parked at chat.judge.answered
///   answerMoves / Dropped     it is let go
///   switchOff                 the queue's op judgeMode
///   edit, newThread, undo…    the queue's ops edit, thread and threadUndo
///   folderFails…              the thread's folder cannot be made
///   turnEnds…                 OnTurnEndedAsync(done)
/// </summary>
sealed class ChatAutoMoveDriver : IScenarioDriver
{
    public const string Fixture = "chat-moves-by-itself";

    private const string Chat = "chat", Answered = "chat.judge.answered", Asker = "judge";
    private const string Typed = "write a changelog for the last release", Changed = "write a changelog for this release only";

    private readonly SeamControl _seams = new();
    private readonly TaskCompletionSource<string?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<ChatThreadPlace> _folder = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<string> _given = [];
    private readonly TranscriptStore _files;
    private readonly ChatQueueService _queue;
    private string _item = "";
    private volatile string _mode = ThreadJudgeModes.Auto;
    private int _asked, _turn;
    private bool _running = true, _decided, _back, _failed, _over;

    public ChatAutoMoveDriver(string root)
    {
        Directory.CreateDirectory(root);
        _files = new TranscriptStore(root);
        _queue = new ChatQueueService(new Agent(this), new ChatQueueStore(_files), (_, _, _) => { }, new FakeTimeProvider(DateTimeOffset.UtcNow))
        {
            ThreadHost = new Folders(this), ThreadStore = new ChatThreadStore(_files), Judge = new ThreadJudge(new Model(this)),
            JudgeModeOf = _ => _mode,
            SetJudgeMode = (_, mode) => { _mode = mode; return true; },
        };
    }

    private sealed class Agent(ChatAutoMoveDriver driver) : IChatQueueAgent
    {
        public bool IsTurnRunning(string chatId) => Volatile.Read(ref driver._running);
        public bool HasPendingQuestion(string chatId) => false;
        public void Interrupt(string chatId) { }
        public ChatRecent RecentOf(string chatId) => ChatRecent.None.WithMessage("fix the login form").WithAnswer("Working on it.");
        public void StartTurn(string chatId, string text, Action accepted)
        {
            Volatile.Write(ref driver._running, true);
            accepted();
            lock (driver._given) driver._given.Add(text);
        }
    }

    private sealed class Folders(ChatAutoMoveDriver driver) : IChatThreadHost
    {
        public Task<bool> CanCreateAsync(string chatId) => Task.FromResult(true);
        public Task<ChatThreadPlace> CreateAsync(string chatId) => driver._folder.Task;
        public Task DiscardAsync(ChatThreadPlace place) => Task.CompletedTask;
        public Task StopAsync(string chatId) => Task.CompletedTask;
        public Task<ChatThreadChanges?> ChangesAsync(string root, string baseSha) => Task.FromResult<ChatThreadChanges?>(null);
    }

    private sealed class Model(ChatAutoMoveDriver driver) : IStateModel
    {
        string IStateModel.Model => "the driver";
        public Task<string?> AskAsync(string system, string prompt, CancellationToken ct)
        {
            Interlocked.Increment(ref driver._asked);
            return driver._answer.Task;
        }
    }

    public async Task<Reply?> StartAsync()
    {
        // The question runs in the flow of the op that asked it: that is how the pause point knows it.
        await Task.Run(async () =>
        {
            SeamControl.Actor = Asker;
            var q = await _queue.ApplyAsync(Chat, "add", Typed, null);
            _item = (string)q.Items[0]["id"]!;
        });
        return await Waits.UntilAsync(() => Volatile.Read(ref _asked) == 1) ? null : Reply.Fault("the judge was not asked");
    }

    public void Dispose()
    {
        _seams.Dispose();
        _queue.Dispose();
        _files.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        try { return await StepAsync(r); }
        catch (ChatQueueRefusedException e) { return Reply.Refused("refused", e.Message); }
    }

    private async Task<Reply> StepAsync(Request r)
    {
        switch (r.Action)
        {
            case "judgeAnswers":
                _seams.Arm(Asker, Answered);
                _answer.SetResult("""{"to":"new","title":"Release changelog"}""");
                return await _seams.UntilParkedAsync(Asker, Answered) ? Reply.Done() : Reply.Fault("the answer did not come back");
            case "answerMoves" or "answerDropped":
                if (!_seams.Go(Asker)) return Reply.Fault("no answer was held");
                _over = await Waits.UntilAsync(() => !_queue.IsJudging(Chat));
                return _over ? Reply.Done() : Reply.Fault("the answer was not dealt with");
            case "switchOff":
                await _queue.ApplyAsync(Chat, "judgeMode", ThreadJudgeModes.Off, null);
                return Reply.Done();
            case "edit":
                await _queue.ApplyAsync(Chat, "edit", Changed, _item);
                _decided = true;
                return Reply.Done();
            case "newThread":
                await _queue.ApplyAsync(Chat, "thread", null, _item);
                _decided = true;
                return Reply.Done();
            case "undo" or "undoAsked" or "undoIdle":
                await _queue.ApplyAsync(Chat, "threadUndo", null, _item);
                _decided = _back = true;
                return Reply.Done();
            case "folderFails":
                _folder.SetException(new ChatQueueRefusedException("no folder"));
                _failed = await Waits.UntilAsync(() => Item() is { } item
                    && (string)item["state"]! == ChatQueueStates.Queued && item["suggested"] is not null);
                return _failed ? Reply.Done() : Reply.Fault("the message did not come back, marked");
            case "folderFailsIdle":
                // The message is marked first and sent after it: the mark alone does not say that the step is over.
                _folder.SetException(new ChatQueueRefusedException("no folder"));
                return await Waits.UntilAsync(() => Item() is null && Given() > 0) ? Reply.Done() : Reply.Fault("the message was not sent here");
            case "turnEnds" or "turnEndsMoving":
                Volatile.Write(ref _running, false);
                await _queue.OnTurnEndedAsync(Chat, ++_turn, AgentTurnOutcomes.Done).WaitAsync(TimeSpan.FromSeconds(20));
                return Reply.Done();
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    private int Given() { lock (_given) return _given.Count; }

    private Dictionary<string, object?>? Item() => _queue.Snapshot(Chat).Items.FirstOrDefault(i => (string)i["id"]! == _item);

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Question" => Reply.Ok(_over ? "Over" : _seams.ParkedAt(Asker) == Answered ? "Given" : "Open"),
        "Mode" => Reply.Ok(_mode == ThreadJudgeModes.Off ? "Off" : "Auto"),
        "User" => Reply.Ok(_decided ? "Decided" : "Silent"),
        "Turn" => Reply.Ok(Volatile.Read(ref _running) ? "Running" : "Ended"),
        "Message" => Message(),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private Reply Message()
    {
        var given = Given();
        var queue = _queue.Snapshot(Chat);
        if (queue.Paused is { } why) return Reply.Fault($"the queue is paused: {why}");
        if (Volatile.Read(ref _asked) != 1) return Reply.Fault("the judge was asked again");
        var item = queue.Items.FirstOrDefault(i => (string)i["id"]! == _item);
        if (item is null) return Reply.Ok(given == 1 ? "Sent" : $"gone, and given {given} times");
        if (given > 0) return Reply.Fault("the message waits and was given to the agent");
        if ((string)item["state"]! == ChatQueueStates.Moving) return Reply.Ok(item["auto"] is null ? "Asked" : "Moving");
        if (item["auto"] is not null) return Reply.Fault("the message waits and says it moves");
        return Reply.Ok(_back ? "Back" : _failed ? "Returned" : (string)item["text"]! == Changed ? "Edited" : "Waiting");
    }
}
