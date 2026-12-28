using BeagleTerm.Agents;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.StateSummary;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/chat-judge-race.kdl against a ChatQueueService and a ThreadJudge. The model, the agent and the folders are the
/// driver's: what the agent was given is counted here.
///
/// Bindings:
///   judgeAnswers           the model answers, and the answer is parked at chat.judge.answered
///   answerMarks / Dropped  it is let go
///   edit…, newThread…, undo  the queue's ops edit, thread and threadUndo
///   turnEnds…              OnTurnEndedAsync(done)
/// </summary>
sealed class ChatJudgeDriver : IScenarioDriver
{
    public const string Fixture = "chat-being-judged";

    private const string Chat = "chat", Answered = "chat.judge.answered", Asker = "judge";
    private const string Typed = "write a changelog for the last release", Changed = "write a changelog for this release only";

    private readonly SeamControl _seams = new();
    private readonly TaskCompletionSource<string?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<string> _given = [];
    private readonly TranscriptStore _files;
    private readonly ChatQueueService _queue;
    private string _item = "";
    private int _asked, _turn;
    private bool _running = true, _back, _over;

    public ChatJudgeDriver(string root)
    {
        Directory.CreateDirectory(root);
        _files = new TranscriptStore(root);
        _queue = new ChatQueueService(new Agent(this), new ChatQueueStore(_files), (_, _, _) => { }, new FakeTimeProvider(DateTimeOffset.UtcNow))
        {
            ThreadHost = new Folders(), ThreadStore = new ChatThreadStore(_files), Judge = new ThreadJudge(new Model(this)),
        };
    }

    private sealed class Agent(ChatJudgeDriver driver) : IChatQueueAgent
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

    private sealed class Folders : IChatThreadHost
    {
        public Task<bool> CanCreateAsync(string chatId) => Task.FromResult(true);
        public Task<ChatThreadPlace> CreateAsync(string chatId) => new TaskCompletionSource<ChatThreadPlace>().Task;
        public Task DiscardAsync(ChatThreadPlace place) => Task.CompletedTask;
        public Task StopAsync(string chatId) => Task.CompletedTask;
        public Task<ChatThreadChanges?> ChangesAsync(string root, string baseSha) => Task.FromResult<ChatThreadChanges?>(null);
    }

    private sealed class Model(ChatJudgeDriver driver) : IStateModel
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
            case "answerMarks" or "answerDropped":
                if (!_seams.Go(Asker)) return Reply.Fault("no answer was held");
                _over = await Waits.UntilAsync(() => !_queue.IsJudging(Chat));
                return _over ? Reply.Done() : Reply.Fault("the answer was not dealt with");
            case "edit" or "editMarked":
                await _queue.ApplyAsync(Chat, "edit", Changed, _item);
                return Reply.Done();
            case "newThread" or "newThreadMarked":
                await _queue.ApplyAsync(Chat, "thread", null, _item);
                return Reply.Done();
            case "undo":
                await _queue.ApplyAsync(Chat, "threadUndo", null, _item);
                _back = true;
                return Reply.Done();
            case "turnEnds" or "turnEndsMarked":
                Volatile.Write(ref _running, false);
                await _queue.OnTurnEndedAsync(Chat, ++_turn, AgentTurnOutcomes.Done).WaitAsync(TimeSpan.FromSeconds(20));
                return Reply.Done();
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    private Dictionary<string, object?>? Item() => _queue.Snapshot(Chat).Items.FirstOrDefault(i => (string)i["id"]! == _item);

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Question" => Reply.Ok(_over ? "Over" : _seams.ParkedAt(Asker) == Answered ? "Given" : "Open"),
        "Mark" => Reply.Ok(Item()?["suggested"] is null ? "None" : "On"),
        "Message" => Message(),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private Reply Message()
    {
        int given;
        lock (_given) given = _given.Count;
        var item = Item();
        if (item is null) return Reply.Ok(given == 1 ? "Sent" : $"gone, and given {given} times");
        if (given > 0) return Reply.Fault("the message waits and was given to the agent");
        if ((string)item["state"]! == ChatQueueStates.Moving) return Reply.Ok("Moving");
        return Reply.Ok(_back ? "Back" : (string)item["text"]! == Changed ? "Edited" : "Waiting");
    }
}
