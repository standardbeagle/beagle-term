using BeagleTerm.Agents;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/chat-thread-race.kdl against a ChatQueueService over its real files. The agents and the folders are the driver's:
/// what an agent was given is counted here, never read from the queue that says it sent it.
///
/// Bindings:
///   ask, undo…, resume…  the queue's ops thread, threadUndo and resume
///   folderMade / Fails   the host's CreateAsync answers
///   nobodyStarts         the test clock passes ThreadStartTimeout
///   claim, startFails    ClaimThreadAsync and ReleaseThreadAsync, as process.spawn {threadOf} calls them
///   save, letGo…         TakeThreadAsync on its own task, parked at chat.thread.saved, then let go
///   earlier…             the undone request's CreateAsync answers, or its TakeThreadAsync comes
///   turnEnds…            OnTurnEndedAsync(done)
///   restart              the files as they are, copied, under a new service; the old one and its agents no longer count
/// </summary>
sealed class ChatThreadDriver : IScenarioDriver
{
    public const string Fixture = "chat-with-a-waiting-message";

    private const string Chat = "chat", Saved = "chat.thread.saved", Taker = "take";

    private readonly SeamControl _seams = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly string _root;
    private readonly List<string> _here = [], _there = [];
    private readonly List<(ChatQueueService Service, TranscriptStore Files)> _all = [];
    private Agents _agents = null!;
    private Folders _folders = null!;
    private string _files = "", _item = "";
    private bool _over;
    private int _taken;
    private TaskCompletionSource<ChatThreadPlace>? _earlierFolder;
    private ChatThreadPlace? _place, _earlierPlace;
    private Task<bool>? _take;
    private Task? _undo;

    public ChatThreadDriver(string root)
    {
        _root = root;
        Start();
    }

    private ChatQueueService Queue => _all[^1].Service;

    private void Start()
    {
        _files = Path.Combine(_root, "d" + _all.Count);
        Directory.CreateDirectory(_files);
        var files = new TranscriptStore(_files);
        _agents = new Agents(this);
        _folders = new Folders();
        _all.Add((new ChatQueueService(_agents, new ChatQueueStore(files), (_, _, _) => { }, _time)
        {
            ThreadHost = _folders, ThreadStore = new ChatThreadStore(files),
        }, files));
    }

    private sealed class Agents(ChatThreadDriver driver) : IChatQueueAgent
    {
        public readonly HashSet<string> Running = [];
        public bool Dead;
        public bool IsTurnRunning(string chatId) { lock (Running) return Running.Contains(chatId); }
        public bool HasPendingQuestion(string chatId) => false;
        public void Interrupt(string chatId) { }
        public void StartTurn(string chatId, string text, Action accepted)
        {
            lock (Running) Running.Add(chatId);
            accepted();
            var given = chatId == Chat ? driver._here : driver._there;
            if (!Dead) lock (given) given.Add(text);
        }
    }

    private sealed class Folders : IChatThreadHost
    {
        public TaskCompletionSource<ChatThreadPlace>? Making;
        public readonly List<ChatThreadPlace> Removed = [];
        public Task<ChatThreadPlace> CreateAsync(string chatId) =>
            (Making = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        public Task<bool> CanCreateAsync(string chatId) => Task.FromResult(true);
        public Task DiscardAsync(ChatThreadPlace place) { lock (Removed) Removed.Add(place); return Task.CompletedTask; }
        public Task StopAsync(string chatId) => Task.CompletedTask;
        public Task<ChatThreadChanges?> ChangesAsync(string root, string baseSha) => Task.FromResult<ChatThreadChanges?>(null);
        public bool WasRemoved(ChatThreadPlace place) { lock (Removed) return Removed.Contains(place); }
    }

    private static ChatThreadPlace NewPlace()
    {
        var root = "/w/" + Guid.NewGuid().ToString("N")[..8];
        return new(root, root, "thread/x", "0", "/p", 0);
    }

    public async Task<Reply?> StartAsync()
    {
        _agents.Running.Add(Chat);
        var q = await Queue.ApplyAsync(Chat, "add", "the message", null);
        _item = (string)q.Items[0]["id"]!;
        return null;
    }

    public void Dispose()
    {
        _seams.Dispose();
        foreach (var (service, files) in _all)
        {
            service.Dispose();
            files.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
        }
    }

    private Task OpAsync(string op) => Queue.ApplyAsync(Chat, op, null, _item);

    private static async Task<Reply> UntilAsync(Func<bool> done, string what) =>
        await Waits.UntilAsync(done) ? Reply.Done() : Reply.Fault("not seen: " + what);

    public async Task<Reply> PerformAsync(Request r)
    {
        try { return await StepAsync(r); }
        catch (ChatQueueRefusedException e) { return Reply.Refused("refused", e.Message); }
    }

    private async Task<Reply> StepAsync(Request r)
    {
        switch (r.Action)
        {
            case "ask":
                _folders.Making = null;
                await OpAsync("thread");
                return await UntilAsync(() => _folders.Making is not null, "a folder being made");
            case "folderMade":
                _folders.Making!.SetResult(NewPlace());
                return await UntilAsync(() => Item()?["thread"] is not null, "the folder");
            case "folderFails":
                _folders.Making!.SetException(new IOException("no room"));
                return await UntilAsync(() => Queue.Snapshot(Chat).Paused is not null, "the reason");
            case "nobodyStarts":
                _time.Advance(Queue.ThreadStartTimeout);
                return await UntilAsync(() => Queue.Snapshot(Chat).Paused is not null, "the reason");
            case "claim":
                _place = await Queue.ClaimThreadAsync(Chat, _item);
                return _place is null ? Reply.Refused("thread-gone", null) : Reply.Done();
            case "startFails":
                await Queue.ReleaseThreadAsync(Chat, _item, _place!, ChatQueuePauses.ThreadNotStarted);
                _place = null;
                return Reply.Done();
            case "save":
                _seams.Arm(Taker, Saved);
                _take = Task.Run(async () =>
                {
                    SeamControl.Actor = Taker;
                    return await Queue.TakeThreadAsync(Chat, _item, _place!, "thread" + ++_taken);
                });
                return await _seams.UntilParkedAsync(Taker, Saved) ? Reply.Done() : Reply.Fault("the hand-over did not reach its second save");
            case "undoMeanwhile":
                _undo = Task.Run(() => OpAsync("threadUndo"));
                // Answered now, it did not wait: the observation says so.
                await _seams.SettleAsync("undo", _undo);
                return Reply.Done();
            case "letGo" or "letGoAndRefuse":
                if (!_seams.Go(Taker)) return Reply.Fault("no hand-over was under way");
                if (!await _take!.WaitAsync(TimeSpan.FromSeconds(20))) return Reply.Fault("the thread was not given the message");
                if (_undo is not null) await _undo.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(20));
                return Reply.Done();
            case "undoAsked" or "undoAskedAndSend":
                _earlierFolder = _folders.Making;
                await OpAsync("threadUndo");
                return Reply.Done();
            case "undoReady" or "undoReadyAndSend":
                await OpAsync("threadUndo");
                return Reply.Done();
            case "undoStarting" or "undoStartingAndSend":
                (_earlierPlace, _place) = (_place, null);
                await OpAsync("threadUndo");
                return Reply.Done();
            case "earlierFolderComes":
            {
                var place = NewPlace();
                _earlierFolder!.SetResult(place);
                _earlierFolder = null;
                return await UntilAsync(() => _folders.WasRemoved(place), "the undone request's folder removed");
            }
            case "earlierAgentStarts":
                await Queue.TakeThreadAsync(Chat, _item, _earlierPlace!, "thread" + ++_taken);
                _earlierPlace = null;
                return Reply.Done();
            case "resume" or "resumeAndSend":
                await OpAsync("resume");
                return Reply.Done();
            case "turnEnds" or "turnEndsAndSends":
                _over = true;
                lock (_agents.Running) _agents.Running.Remove(Chat);
                await Queue.OnTurnEndedAsync(Chat, 1, AgentTurnOutcomes.Done);
                return Reply.Done();
            case "restart":
            {
                _agents.Dead = true;
                var before = _files;
                Start();
                foreach (var file in Directory.GetFiles(before, "*", SearchOption.AllDirectories))
                {
                    var copy = Path.Combine(_files, Path.GetRelativePath(before, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                    File.Copy(file, copy, overwrite: true);
                }
                // The dead one's hand-over ends on its own files, and what it sends no longer counts.
                _seams.Go(Taker);
                (_over, _place) = (true, null);
                Queue.LoadRecovered();
                return Reply.Done();
            }
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    private Dictionary<string, object?>? Item() => Queue.Snapshot(Chat).Items.FirstOrDefault(i => (string)i["id"]! == _item);

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Turn" => Reply.Ok(_over ? "Over" : "Running"),
        "ChatAgent" => Given(_here),
        "ThreadAgent" => Given(_there),
        "Earlier" => Reply.Ok(_earlierFolder is not null ? "Making" : _earlierPlace is not null ? "Starting" : "None"),
        "Undo" => Reply.Ok(_undo switch
        {
            null => "None",
            { IsCompleted: false } => "Waits",
            { IsFaulted: true, Exception.InnerException: ChatQueueRefusedException } => "Refused",
            _ => "Undone",
        }),
        "Message" => Message(),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private static Reply Given(List<string> given)
    {
        lock (given) return Reply.Ok(given.Count switch { 0 => "None", 1 => "Has", var n => n + " times" });
    }

    private Reply Message()
    {
        var q = Queue.Snapshot(Chat);
        var item = Item();
        if (item is null) return Reply.Ok(q.Threads.Count == 1 ? "InThread" : "SentHere");
        if (q.Threads.Count > 0) return Reply.Fault("the message waits in the chat and is listed as a thread");
        return Reply.Ok((string)item["state"]! switch
        {
            ChatQueueStates.Queued => q.Paused is null ? "Waiting" : "Held",
            ChatQueueStates.Moving when item["thread"] is not null => "Ready",
            ChatQueueStates.Moving when _seams.ParkedAt(Taker) == Saved => "Saved",
            ChatQueueStates.Moving => _place is null ? "Asked" : "Starting",
            var other => other,
        });
    }
}
