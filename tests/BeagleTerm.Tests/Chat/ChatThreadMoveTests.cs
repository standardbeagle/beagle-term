using BeagleTerm.Agents;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// A message moving from a chat's queue into its own thread: sent once, never lost, back in its place when the move stops
/// anywhere (docs/design/chat-threads.md). No daemon and no git: the host and the agents are fakes.
/// </summary>
public sealed class ChatThreadMoveTests : IAsyncLifetime
{
    private const string Chat = "chat-1";
    private const string Thread = "thread-1";

    private readonly TestTempDir _dir = TestTempDir.Create("chat-thread");
    private readonly WatchedTime _time = new();
    private readonly FakeAgent _agent = new();
    private readonly FakeHost _host = new();
    private TranscriptStore _store = null!;
    private ChatQueueService _svc = null!;
    /// <summary>A file no server can read for now.</summary>
    private volatile string? _held, _alsoHeld;

    public Task InitializeAsync()
    {
        _store = new TranscriptStore(_dir.Path, openRead: path => path == _held || path == _alsoHeld ? throw new IOException("held by a scanner") : SharedFile.OpenRead(path));
        _svc = NewService();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _svc.Dispose();
        await _store.DisposeAsync();
        _dir.Dispose();
    }

    private ChatQueueService NewService() =>
        new(_agent, new ChatQueueStore(_store), (_, _, _) => { }, _time)
        {
            ThreadHost = _host,
            ThreadStore = new ChatThreadStore(_store),
        };

    private sealed class WatchedTime : FakeTimeProvider
    {
        public Action<TimeSpan>? TimerMade;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimerMade?.Invoke(dueTime);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed class FakeAgent : IChatQueueAgent
    {
        public readonly HashSet<string> Running = [];
        public readonly List<(string Chat, string Text)> Sent = [];
        public bool IsTurnRunning(string chatId) => Running.Contains(chatId);
        public bool HasPendingQuestion(string chatId) => false;
        public void StartTurn(string chatId, string text, Action accepted)
        {
            Running.Add(chatId);
            accepted();
            Sent.Add((chatId, text));
        }
        public void Interrupt(string chatId) { }
    }

    private sealed class FakeHost : IChatThreadHost
    {
        public TaskCompletionSource<ChatThreadPlace> Place = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<ChatThreadPlace> Discarded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<string> Stopped = [];
        public Exception? StopFails;
        public Task<ChatThreadPlace> CreateAsync(string chatId) => Place.Task;
        public Task<bool> CanCreateAsync(string chatId) => Task.FromResult(true);
        public Task DiscardAsync(ChatThreadPlace place) { Discarded.TrySetResult(place); return Task.CompletedTask; }
        public Task StopAsync(string chatId)
        {
            if (StopFails is not null) throw StopFails;
            Stopped.Add(chatId);
            return Task.CompletedTask;
        }
        public Func<Task<ChatThreadChanges?>> Changes = () => Task.FromResult<ChatThreadChanges?>(new(2, ["a.cs", "b.cs"]));
        public Task<ChatThreadChanges?> ChangesAsync(string root, string baseSha) => Changes();
        public void Ready() => Place.SetResult(Folder);
        public static readonly ChatThreadPlace Folder = new("/w/app", "/w", "thread/x", "abc", "/p", 3);
    }

    private static List<string> Lines(ChatQueueSnapshot q) => q.Items.Select(i => $"{i["text"]}:{i["state"]}").ToList();
    private static string Id(ChatQueueSnapshot q, int index) => (string)q.Items[index]["id"]!;
    private List<string> SentTo(string chat) => _agent.Sent.Where(s => s.Chat == chat).Select(s => s.Text).ToList();

    private static async Task Until(Func<bool> done)
    {
        using var hang = TestTimeouts.HangToken();
        while (!done()) await Task.Delay(10, hang.Token);
    }

    /// <summary>
    /// Asks for the message's thread. A machine can hold the queue's file so long that the move is not saved: then every
    /// message must still be here, and saved once the file is free. It is asked for again after that.
    /// </summary>
    private async Task AskForThreadAsync(string id)
    {
        while (true)
        {
            var before = _svc.Snapshot(Chat).Items.Select(i => (string)i["text"]!).ToList();
            var q = await _svc.ApplyAsync(Chat, "thread", null, id);
            if ((string)q.Items.Single(i => (string)i["id"]! == id)["state"]! == ChatQueueStates.Moving) return;

            Assert.Equal(ChatQueuePauses.NotSaved, q.Paused);
            Assert.True(_svc.IsBehindForTests(Chat));
            Assert.Equal(before, q.Items.Select(i => (string)i["text"]!));
            Assert.Empty(SentTo(Thread));
            _notSaved?.Invoke();
            await Until(() =>
            {
                _time.Advance(TimeSpan.FromMinutes(1));
                return !_svc.IsBehindForTests(Chat);
            });
            Assert.Equal(before, new ChatQueueStore(_store).LoadAll().Single(c => c.ChatId == Chat).Items.Select(i => i.Text));
            // With a turn running, Resume sends nothing yet: the queue is as it was before the first request.
            if (_agent.Running.Contains(Chat)) await _svc.ApplyAsync(Chat, "resume", null, null);
        }
    }

    /// <summary>Called when a move was not saved: lets go of the file a test holds.</summary>
    private Action? _notSaved;

    [Fact]
    public async Task AMoveThatCouldNotBeSaved_KeepsEveryMessage_SavesThemLater_AndCanBeAskedForAgain()
    {
        _agent.Running.Add(Chat);
        await _svc.ApplyAsync(Chat, "add", "a", null);
        var id = Id(await _svc.ApplyAsync(Chat, "add", "b", null), 0);
        var inTheWay = _store.PathFor(ChatQueueStore.Kind, Chat) + ".tmp";
        Directory.CreateDirectory(inTheWay);
        var refused = 0;
        _notSaved = () =>
        {
            refused++;
            Directory.Delete(inTheWay);
        };

        await AskForThreadAsync(id);
        Assert.Equal(1, refused);
        Assert.Equal(["a:moving", "b:queued"], Lines(_svc.Snapshot(Chat)));
        _host.Ready();
        await Until(() => _svc.Snapshot(Chat).Items[0]["thread"] is not null);
        Assert.NotNull(await _svc.ClaimThreadAsync(Chat, id));
        Assert.True(await _svc.TakeThreadAsync(Chat, id, FakeHost.Folder, Thread));
        Assert.Equal(["a"], SentTo(Thread));
        await EndTurn(Chat);
        Assert.Equal(["b"], SentTo(Chat));
    }

    /// <summary>A busy chat with "a", "b" waiting; "a" is asked to run in a thread. Its item id.</summary>
    private async Task<string> MoveFirstAsync(bool ready = true)
    {
        _agent.Running.Add(Chat);
        await _svc.ApplyAsync(Chat, "add", "a", null);
        var q = await _svc.ApplyAsync(Chat, "add", "b", null);
        var id = Id(q, 0);
        await AskForThreadAsync(id);
        if (ready)
        {
            _host.Ready();
            await Until(() => _svc.Snapshot(Chat).Items[0]["thread"] is not null);
        }
        return id;
    }

    private Task EndTurn(string chat, long ordinal = 1)
    {
        _agent.Running.Remove(chat);
        return _svc.OnTurnEndedAsync(chat, ordinal, AgentTurnOutcomes.Done);
    }

    [Fact]
    public async Task TheMessageIsSentByItsThread_Once_AndTheChatListsTheThread()
    {
        var id = await MoveFirstAsync();
        Assert.Equal("/w/app", (await _svc.ClaimThreadAsync(Chat, id))!.Cwd);
        Assert.True(await _svc.TakeThreadAsync(Chat, id, FakeHost.Folder, Thread));

        Assert.Equal(["a"], SentTo(Thread));
        var q = _svc.Snapshot(Chat);
        Assert.Equal(["b:queued"], Lines(q));
        var thread = Assert.Single(q.Threads);
        Assert.Equal((id, Thread, "a", 3), (thread["id"], thread["chatId"], thread["text"], thread["uncommitted"]));

        await EndTurn(Chat);
        Assert.Equal(["b"], SentTo(Chat));
    }

    /// <summary>One slot, which a test may take for something else first.</summary>
    private BacklogService OneSlot()
    {
        var slots = new BacklogService(new BacklogStore(null), _time, maxRunning: 1) { NudgeOnChange = false };
        slots.RoomChanged = () => _ = Task.Run(_svc.RetryWaitingThreads);
        _svc.Slots = slots;
        return slots;
    }

    [Fact]
    public async Task WithNoRoom_TheMessageWaits_SaysWhy_AndMovesOnceThereIs()
    {
        using var slots = OneSlot();
        Assert.Null(slots.TryTake("other"));
        var id = await MoveFirstAsync(ready: false);
        await Until(() => _svc.Snapshot(Chat).Items[0]["waiting"] is not null);
        Assert.StartsWith("1 of 1 agents running", (string)_svc.Snapshot(Chat).Items[0]["waiting"]!);

        // The chat goes on with the rest meanwhile, and the waiting message is not sent there.
        await EndTurn(Chat);
        Assert.Equal(["b"], SentTo(Chat));

        _host.Ready();
        slots.Free("other");
        await Until(() => _svc.Snapshot(Chat).Items[0]["thread"] is not null);
        Assert.Null(_svc.Snapshot(Chat).Items[0]["waiting"]);
        await _svc.ClaimThreadAsync(Chat, id);
        Assert.True(await _svc.TakeThreadAsync(Chat, id, FakeHost.Folder, Thread));
        Assert.Equal(["a"], SentTo(Thread));

        // The slot is the thread's process's now, and goes with it.
        Assert.Equal(1, slots.RunningCount);
        slots.OnExited(Thread, 0);
        Assert.Equal(0, slots.RunningCount);
    }

    [Fact]
    public async Task UndoOfAWaitingMessage_SendsItHere_AndGivesUpItsTurn()
    {
        using var slots = OneSlot();
        Assert.Null(slots.TryTake("other"));
        var id = await MoveFirstAsync(ready: false);
        await Until(() => _svc.Snapshot(Chat).Items[0]["waiting"] is not null);
        await _svc.ApplyAsync(Chat, "threadUndo", null, id);
        await EndTurn(Chat);
        Assert.Equal(["a"], SentTo(Chat));

        slots.Free("other");
        Assert.Null(slots.TryTake("next"));
    }

    [Fact]
    public async Task AThreadThatDoesNotStart_GivesItsSlotBack()
    {
        using var slots = OneSlot();
        var id = await MoveFirstAsync();
        Assert.Equal(1, slots.RunningCount);
        await _svc.ClaimThreadAsync(Chat, id);
        await _svc.ReleaseThreadAsync(Chat, id, FakeHost.Folder, ChatQueuePauses.ThreadNotStarted);
        Assert.Equal(0, slots.RunningCount);
    }

    /// <summary>"a" runs in its thread, "b" was sent in the chat, and both turns are over.</summary>
    private async Task<string> FinishedThreadAsync(string? message = "Fixed\nand tested.", string outcome = AgentTurnOutcomes.Done)
    {
        var id = await MoveFirstAsync();
        await _svc.ClaimThreadAsync(Chat, id);
        await _svc.TakeThreadAsync(Chat, id, FakeHost.Folder, Thread);
        await EndTurn(Chat);
        await EndTurn(Chat, 2);
        await EndThreadTurn(message, outcome);
        return id;
    }

    private Task EndThreadTurn(string? message, string outcome = AgentTurnOutcomes.Done, long ordinal = 1)
    {
        _agent.Running.Remove(Thread);
        return _svc.OnThreadTurnEndedAsync(Thread, ordinal, outcome, message);
    }

    private Dictionary<string, object?>? Result() => (Dictionary<string, object?>?)Assert.Single(_svc.Snapshot(Chat).Threads)["result"];

    [Fact]
    public async Task AFinishedThread_ShowsItsResultInTheChat_AndSendsNothingThere()
    {
        await FinishedThreadAsync();
        var result = Result()!;
        Assert.Equal((AgentTurnOutcomes.Done, "Fixed\nand tested.", 2, true),
            (result["outcome"], result["message"], result["files"], result["review"]));
        Assert.Equal(["b"], SentTo(Chat));

        // A later announcement of the same end knows less, and changes nothing.
        await _svc.OnThreadTurnEndedAsync(Thread, 1, AgentTurnOutcomes.Done, null);
        Assert.Equal("Fixed\nand tested.", Result()!["message"]);
    }

    [Fact]
    public async Task WhileTheThreadWorksAgain_ItsOldResultIsNotShown()
    {
        await FinishedThreadAsync();
        _agent.Running.Add(Thread);
        await _svc.OnThreadTurnBeganAsync(Thread);
        Assert.Null(Result());
        await EndThreadTurn("More.", ordinal: 2);
        Assert.Equal("More.", Result()!["message"]);
    }

    [Fact]
    public async Task ASlowReadOfAnOlderTurn_DoesNotReplaceANewerResult()
    {
        await FinishedThreadAsync();
        var slow = new TaskCompletionSource<ChatThreadChanges?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.Changes = () => slow.Task;
        var older = EndThreadTurn("second", ordinal: 2);
        _host.Changes = () => Task.FromResult<ChatThreadChanges?>(null);
        await EndThreadTurn("third", ordinal: 3);
        slow.SetResult(new(9, []));
        await older;
        Assert.Equal(("third", (int?)null), (Result()!["message"], Result()!["files"]));
    }

    [Fact]
    public async Task TellThisChat_GoesWithTheNextMessage_Once_AndStartsNothing()
    {
        var id = await FinishedThreadAsync();
        var q = await _svc.ApplyAsync(Chat, "threadTell", null, id);
        Assert.True(q.Telling);
        Assert.Equal(["b"], SentTo(Chat));

        await _svc.ApplyAsync(Chat, "add", "next", null);
        Assert.Equal("next\n\n[A separate thread finished: a. 2 files changed on branch thread/x, not merged. Its folder: /w/app]\n"
            + "[Its last message: Fixed and tested.]", SentTo(Chat)[1]);
        q = _svc.Snapshot(Chat);
        Assert.False(q.Telling);
        Assert.Equal(true, q.Threads[0]["told"]);

        await EndTurn(Chat, 3);
        await _svc.ApplyAsync(Chat, "add", "after", null);
        Assert.Equal("after", SentTo(Chat)[2]);
    }

    [Fact]
    public async Task ASlashCommand_LeavesTheResultForTheMessageAfterIt()
    {
        var id = await FinishedThreadAsync();
        await _svc.ApplyAsync(Chat, "threadTell", null, id);
        await _svc.ApplyAsync(Chat, "add", "/compact", null);
        Assert.Equal("/compact", SentTo(Chat)[1]);
        Assert.True(_svc.Snapshot(Chat).Telling);
    }

    /// <summary>The row names the branch: while its work is not on main, nothing takes it off the list.</summary>
    [Theory]
    [InlineData("threadHide")]
    [InlineData("threadBack")]
    public async Task WithWorkThatIsNotOnMain_ItStaysListed_UntilThatIsSettled(string act)
    {
        var id = await FinishedThreadAsync();
        string? left = "thread/x has 2 commits that are not on main. Merge or drop it first";
        _svc.WorkLeft = t => Task.FromResult(t.Branch == "thread/x" ? left : null);
        var refused = await Assert.ThrowsAsync<ChatQueueRefusedException>(() => _svc.ApplyAsync(Chat, act, null, id));
        Assert.Equal(left, refused.Message);
        Assert.Single(_svc.Snapshot(Chat).Threads);
        Assert.Empty(_host.Stopped);
        // Somebody can write to it again, so its folder is not taken away meanwhile.
        Assert.Equal([FakeHost.Folder.Root], _svc.ThreadFolders());

        left = null;
        Assert.Empty((await _svc.ApplyAsync(Chat, act, null, id)).Threads);
        Assert.Empty(_svc.ThreadFolders());
    }

    [Fact]
    public async Task HiddenBeforeClaudeWasTold_ItIsStillTold_ThenGone()
    {
        var id = await FinishedThreadAsync();
        await _svc.ApplyAsync(Chat, "threadTell", null, id);
        var q = await _svc.ApplyAsync(Chat, "threadHide", null, id);
        Assert.Empty(q.Threads);
        Assert.True(q.Telling);

        await _store.FlushAsync();
        using var next = NewService();
        next.LoadRecovered();
        Assert.True(next.Snapshot(Chat).Telling);

        await _svc.ApplyAsync(Chat, "add", "next", null);
        Assert.Contains("[Its last message: Fixed and tested.]", SentTo(Chat)[1]);
        Assert.False(_svc.Snapshot(Chat).Telling);
        Assert.False(_svc.IsThread(Thread));
    }

    [Fact]
    public async Task AThreadThatHasNotFinished_HasNothingToTell()
    {
        var id = await MoveFirstAsync();
        await _svc.ClaimThreadAsync(Chat, id);
        await _svc.TakeThreadAsync(Chat, id, FakeHost.Folder, Thread);
        await Assert.ThrowsAsync<ChatQueueRefusedException>(() => _svc.ApplyAsync(Chat, "threadTell", null, id));
    }

    [Fact]
    public async Task AResultSurvivesARestartOfTheDaemon()
    {
        await FinishedThreadAsync();
        await _store.FlushAsync();
        using var next = NewService();
        next.LoadRecovered();
        var result = (Dictionary<string, object?>)Assert.Single(next.Snapshot(Chat).Threads)["result"]!;
        Assert.Equal("Fixed\nand tested.", result["message"]);
    }

    [Fact]
    public void AThreadAnOlderDaemonKept_IsReadBackWithoutAResult()
    {
        var thread = ChatThread.FromLine("""{"id":"i","text":"t","chatId":"c","cwd":"/w","branch":"b","uncommitted":0,"createdAt":1}""")!;
        Assert.Null(thread.Result);
        Assert.Null(thread.ToWire()["result"]);
    }

    [Fact]
    public async Task TypedStraightIntoAThread_NeverGoesToAnIdleChat()
    {
        var q = await _svc.ApplyAsync(Chat, "thread", "elsewhere", null);
        if (_svc.IsBehindForTests(Chat)) await AskForThreadAsync(Id(q, 0));
        Assert.Empty(_agent.Sent);
        Assert.Equal(["elsewhere:moving"], Lines(_svc.Snapshot(Chat)));
    }

    [Fact]
    public async Task LaterMessagesDoNotWaitForTheMove()
    {
        await MoveFirstAsync(ready: false);
        await EndTurn(Chat);
        Assert.Equal(["b"], SentTo(Chat));
        Assert.Equal(["a:moving"], Lines(_svc.Snapshot(Chat)));
    }

    [Fact]
    public async Task OnlyOneWindowCanStartTheThread()
    {
        var id = await MoveFirstAsync();
        Assert.NotNull(await _svc.ClaimThreadAsync(Chat, id));
        Assert.Null(await _svc.ClaimThreadAsync(Chat, id));
    }

    [Fact]
    public async Task Undo_PutsItBackInItsPlace_AndTheStartedThreadGetsNothing()
    {
        var id = await MoveFirstAsync();
        await _svc.ClaimThreadAsync(Chat, id);
        var q = await _svc.ApplyAsync(Chat, "threadUndo", null, id);
        Assert.Equal(["a:queued", "b:queued"], Lines(q));
        Assert.Null(q.Paused);
        await _host.Discarded.Task.WaitAsync(TestTimeouts.Hang);

        Assert.False(await _svc.TakeThreadAsync(Chat, id, FakeHost.Folder, Thread));
        Assert.Empty(_agent.Sent);
        await EndTurn(Chat);
        Assert.Equal(["a"], SentTo(Chat));
    }

    [Fact]
    public async Task UndoBeforeTheFolderIsMade_RemovesTheFolderWhenItComes()
    {
        var id = await MoveFirstAsync(ready: false);
        await _svc.ApplyAsync(Chat, "threadUndo", null, id);
        _host.Ready();
        await _host.Discarded.Task.WaitAsync(TestTimeouts.Hang);
        Assert.Null(await _svc.ClaimThreadAsync(Chat, id));
    }

    [Fact]
    public async Task AskedAgainAfterUndo_TheFirstRequestsFolderAndAgentAreNotTheSecondOnes()
    {
        var id = await MoveFirstAsync(ready: false);
        var first = _host.Place;
        await _svc.ApplyAsync(Chat, "threadUndo", null, id);
        _host.Place = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await AskForThreadAsync(id);

        first.SetResult(FakeHost.Folder);
        Assert.Equal(FakeHost.Folder, await _host.Discarded.Task.WaitAsync(TestTimeouts.Hang));
        Assert.Null(await _svc.ClaimThreadAsync(Chat, id));

        var second = FakeHost.Folder with { Cwd = "/w2/app", Root = "/w2" };
        _host.Place.SetResult(second);
        await Until(() => _svc.Snapshot(Chat).Items[0]["thread"] is not null);
        Assert.Equal(second, await _svc.ClaimThreadAsync(Chat, id));
        Assert.False(await _svc.TakeThreadAsync(Chat, id, FakeHost.Folder, "thread-0"));
        await _svc.ReleaseThreadAsync(Chat, id, FakeHost.Folder, ChatQueuePauses.ThreadNotStarted);
        Assert.True(await _svc.TakeThreadAsync(Chat, id, second, Thread));
        Assert.Equal(["a"], _agent.Sent.Select(m => m.Text));
    }

    [Fact]
    public async Task AFolderThatCannotBeMade_LeavesTheMessageWaiting_AndSaysWhy()
    {
        await MoveFirstAsync(ready: false);
        _host.Place.SetException(new ChatQueueRefusedException("not in git"));
        await Until(() => _svc.Snapshot(Chat).Paused is not null);
        Assert.Equal("not in git", _svc.Snapshot(Chat).Paused);
        await EndTurn(Chat);
        // Paused: the user asked for a thread, so it is not sent here unasked.
        Assert.Empty(_agent.Sent);
        Assert.Equal(["a:queued", "b:queued"], Lines(_svc.Snapshot(Chat)));
    }

    [Fact]
    public async Task FromAPausedQueue_OnlyThatMessageLeaves_AndUndoSendsNothing()
    {
        var id = await MoveFirstAsync(ready: false);
        _host.Place.SetException(new ChatQueueRefusedException("not in git"));
        await Until(() => _svc.Snapshot(Chat).Paused is not null);
        await EndTurn(Chat);

        _host.Place = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await AskForThreadAsync(id);
        Assert.Equal(["a:queued", "b:queued"], Lines(await _svc.ApplyAsync(Chat, "threadUndo", null, id)));
        Assert.Empty(SentTo(Chat));

        _host.Place = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await AskForThreadAsync(id);
        _host.Ready();
        await Until(() => _svc.Snapshot(Chat).Items[0]["thread"] is not null);
        Assert.NotNull(await _svc.ClaimThreadAsync(Chat, id));
        Assert.True(await _svc.TakeThreadAsync(Chat, id, FakeHost.Folder, Thread));
        Assert.Equal(["a"], SentTo(Thread));
        Assert.Empty(SentTo(Chat));
        var q = _svc.Snapshot(Chat);
        Assert.Equal(["b:queued"], Lines(q));
        Assert.Equal("not in git", q.Paused);
    }

    [Fact]
    public async Task AFolderIsShown_OnlyOnceItsTimeLimitRuns()
    {
        await MoveFirstAsync(ready: false);
        var shownBefore = new List<bool>();
        _time.TimerMade = due =>
        {
            if (due == _svc.ThreadStartTimeout) shownBefore.Add(_svc.Snapshot(Chat).Items[0]["thread"] is not null);
        };
        _host.Ready();
        await Until(() => _svc.Snapshot(Chat).Items[0]["thread"] is not null);
        Assert.Equal([false], shownBefore);
    }

    [Fact]
    public async Task AThreadNobodyStarts_ReturnsTheMessage()
    {
        await MoveFirstAsync();
        _time.Advance(_svc.ThreadStartTimeout);
        await Until(() => _svc.Snapshot(Chat).Paused == ChatQueuePauses.ThreadNotStarted);
        Assert.Equal(["a:queued", "b:queued"], Lines(_svc.Snapshot(Chat)));
        await _host.Discarded.Task.WaitAsync(TestTimeouts.Hang);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("sendNow")]
    [InlineData("thread")]
    public async Task AMessageOnItsWay_IsNotChangedOrSentHere(string op)
    {
        var id = await MoveFirstAsync();
        await Assert.ThrowsAsync<ChatQueueRefusedException>(() => _svc.ApplyAsync(Chat, op, "changed", id));
        Assert.Equal(["a:moving", "b:queued"], Lines(_svc.Snapshot(Chat)));
    }

    [Fact]
    public async Task RemovingAMessageOnItsWay_EndsTheMoveToo()
    {
        var id = await MoveFirstAsync();
        var q = await _svc.ApplyAsync(Chat, "remove", null, id);
        Assert.Equal(["b:queued"], Lines(q));
        await _host.Discarded.Task.WaitAsync(TestTimeouts.Hang);
        Assert.False(await _svc.TakeThreadAsync(Chat, id, FakeHost.Folder, Thread));
    }

    [Fact]
    public async Task ARestartInTheMiddle_PutsTheMessageBack()
    {
        await MoveFirstAsync();
        await _store.FlushAsync();
        using var next = NewService();
        next.LoadRecovered();
        Assert.Equal(["a:queued", "b:queued"], Lines(next.Snapshot(Chat)));
        Assert.Equal(ChatQueuePauses.Restored, next.Snapshot(Chat).Paused);
    }

    [Fact]
    public async Task ARestartBetweenTheTwoSaves_LeavesTheMessageInTheChatOnly()
    {
        var id = await MoveFirstAsync();
        // What a crash after the first save leaves: the message in both files, the chat's still moving.
        await new ChatQueueStore(_store).SaveAsync(Thread, [new ChatQueueItem { Id = id, Text = "a", CreatedAt = _time.GetUtcNow() }]);
        await _store.FlushAsync();
        using var next = NewService();
        next.LoadRecovered();
        Assert.Equal(["a:queued", "b:queued"], Lines(next.Snapshot(Chat)));
        Assert.Empty(next.Snapshot(Thread).Items);
    }

    /// <summary>The list of a chat's threads cannot be read at start: one begun meanwhile is not written over the earlier ones.</summary>
    [Fact]
    public async Task AThreadListReadLate_ComesBack_InFrontOfTheThreadsBegunSince()
    {
        var first = await MoveFirstAsync();
        Assert.NotNull(await _svc.ClaimThreadAsync(Chat, first));
        Assert.True(await _svc.TakeThreadAsync(Chat, first, FakeHost.Folder, Thread));
        var second = Id(_svc.Snapshot(Chat), 0);
        await _store.FlushAsync();
        _svc.Dispose();
        _held = _store.PathFor(ChatThreadStore.Kind, Chat);
        _svc = NewService();
        _svc.LoadRecovered();
        Assert.Empty(_svc.Snapshot(Chat).Threads);

        await AskForThreadAsync(second);
        await Until(() => _svc.Snapshot(Chat).Items[0]["thread"] is not null);
        Assert.NotNull(await _svc.ClaimThreadAsync(Chat, second));
        Assert.True(await _svc.TakeThreadAsync(Chat, second, FakeHost.Folder, "thread-2"));
        Assert.Equal(["b"], Threads(Chat));

        _held = null;
        Assert.Equal(["a"], OnFile());
        await Until(() =>
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            return Threads(Chat).Count == 2 && OnFile().Count == 2;
        });
        Assert.Equal(["a", "b"], Threads(Chat));
        Assert.Equal(["a", "b"], OnFile());

        List<string> Threads(string chat) => [.. _svc.Snapshot(chat).Threads.Select(t => (string)t["text"]!)];
        List<string> OnFile() => [.. new ChatThreadStore(_store).LoadAll().Single(c => c.ChatId == Chat).Threads.Select(t => t.Text)];
    }

    /// <summary>
    /// A crash between the two writes of a restarted chat leaves its thread list under both ids. It is shown once, under the new one,
    /// whichever file could be read at start and whichever was written last. What only one of them lists is kept.
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("old-chat", false)]
    [InlineData("old-chat", true)]
    [InlineData("new-chat", false)]
    [InlineData("new-chat", true)]
    public async Task AThreadListACrashLeftUnderBothIds_IsShownOnce(string? unread, bool oldWrittenLast)
    {
        await LeftUnderBothIdsAsync(oldWrittenLast);
        await new ChatThreadStore(_store).SaveAsync("other-chat", [Row("another chat's", 9)]);
        await RestartAsync(unread);

        _held = null;
        await UntilOldFileIsGoneAsync();
        Assert.Equal(["both", "only old", "only new"], Threads("new-chat"));
        Assert.Empty(Threads("old-chat"));
        Assert.Equal(["another chat's"], Threads("other-chat"));
        Assert.Equal(["another chat's", "both", "only new", "only old"], new ChatThreadStore(_store).LoadAll().SelectMany(l => l.Threads).Select(t => t.Text).Order());
    }

    /// <summary>The new file is read late. What was done with the old one's rows meanwhile stays done.</summary>
    [Fact]
    public async Task ThreadsOfTheOldList_ChangedBeforeTheNewOneIsRead_KeepTheChange()
    {
        await LeftUnderBothIdsAsync(oldWrittenLast: false);
        await RestartAsync("new-chat");
        await _svc.ApplyAsync("old-chat", "threadHide", null, "id-only old");
        await _svc.AdoptAsync("thread restarted", "thread of both", contextRestored: true);

        _held = null;
        await UntilOldFileIsGoneAsync();
        Assert.Equal(["both", "only new"], Threads("new-chat"));
        Assert.Equal("thread restarted", _svc.Snapshot("new-chat").Threads[0]["chatId"]);
    }

    /// <summary>The recovered old chat was restarted, and the new one closed, before the old file could be read: its threads are the open chat's.</summary>
    [Fact]
    public async Task AnOldListReadLate_GoesToTheChatThatContinuesIt_WhenTheOtherWasClosed()
    {
        await LeftUnderBothIdsAsync(oldWrittenLast: false);
        await RestartAsync("old-chat");
        await _svc.AdoptAsync("continued", "old-chat", contextRestored: true);
        await _svc.ForgetAsync("new-chat");

        _held = null;
        await UntilOldFileIsGoneAsync();
        Assert.Equal(["both", "only old"], Threads("continued"));
        Assert.Equal(["both", "only old"], new ChatThreadStore(_store).LoadAll().Single().Threads.Select(t => t.Text));
    }

    /// <summary>The chat was closed before the older file could be read: that goes too.</summary>
    [Fact]
    public async Task AnOldListReadLate_IsDeleted_WhenItsChatWasClosed()
    {
        await LeftUnderBothIdsAsync(oldWrittenLast: false);
        await RestartAsync("old-chat");
        await _svc.ForgetAsync("new-chat");

        _held = null;
        await UntilOldFileIsGoneAsync();
        Assert.Empty(new ChatThreadStore(_store).LoadAll());
        Assert.Empty(Threads("old-chat"));
    }

    /// <summary>The dead old chat was closed before the new one's file could be read: the open chat keeps its threads.</summary>
    [Fact]
    public async Task ANewListReadLate_IsKept_WhenTheOldChatWasClosed()
    {
        await LeftUnderBothIdsAsync(oldWrittenLast: false);
        await RestartAsync("new-chat");
        await _svc.ForgetAsync("old-chat");

        _held = null;
        await Until(() =>
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            return Threads("new-chat").Count > 0;
        });
        Assert.Equal(["both", "only new"], Threads("new-chat"));
        await _store.FlushAsync();
        Assert.Equal(["both", "only new"], new ChatThreadStore(_store).LoadAll().Single().Threads.Select(t => t.Text));
    }

    /// <summary>Both chats are open when the old file is read: the rows are saved before that file goes, also when the first save fails.</summary>
    [Fact]
    public async Task AnOldListReadLate_IsNotDeleted_BeforeItsRowsAreSaved()
    {
        await LeftUnderBothIdsAsync(oldWrittenLast: false);
        await RestartAsync("old-chat");
        await _svc.AdoptAsync("continued", "old-chat", contextRestored: true);

        var (newFile, full) = (_store.PathFor(ChatThreadStore.Kind, "new-chat"), true);
        _store.WritingWholeForTests = path => { if (Volatile.Read(ref full) && path == newFile) throw new IOException("disk full"); };
        _held = null;
        await Until(() =>
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            return Threads("new-chat").Contains("only old");
        });
        Assert.True(_store.Exists(ChatThreadStore.Kind, "old-chat"));
        Volatile.Write(ref full, false);
        await UntilOldFileIsGoneAsync();
        Assert.Equal(["both", "only new", "only old"], new ChatThreadStore(_store).LoadAll().SelectMany(l => l.Threads).Select(t => t.Text).Order());
    }

    private static ChatThread Row(string text, long at) => new("id-" + text, text, "thread of " + text, "/w/app", "thread/x", 0, at);
    private List<string> Threads(string chat) => [.. _svc.Snapshot(chat).Threads.Select(t => (string)t["text"]!)];

    private async Task LeftUnderBothIdsAsync(bool oldWrittenLast)
    {
        var now = DateTime.UtcNow;
        await WriteAsync("old-chat", now.AddSeconds(oldWrittenLast ? 5 : 0), null, Row("both", 1), Row("only old", 2));
        await WriteAsync("new-chat", now, ["old-chat"], Row("both", 1), Row("only new", 3));

        Task WriteAsync(string chat, DateTime at, string[]? former, params ChatThread[] rows) => _store.ResetAsync(ChatThreadStore.Kind, chat,
            new TranscriptHeader { Created = at, FormerKeys = former }, [.. rows.Select(r => r.ToLine())]);
    }

    private async Task RestartAsync(string? unread)
    {
        await _store.FlushAsync();
        _svc.Dispose();
        _held = unread is null ? null : _store.PathFor(ChatThreadStore.Kind, unread);
        _svc = NewService();
        _svc.LoadRecovered();
    }

    private Task UntilOldFileIsGoneAsync() => Until(() =>
    {
        _time.Advance(TimeSpan.FromMinutes(1));
        return !_store.Exists(ChatThreadStore.Kind, "old-chat");
    });

    /// <summary>A chat whose queue file could not be read yet is not empty: its agent is not put to rest.</summary>
    [Fact]
    public async Task AQueueThatIsNotReadYet_IsNotEmpty()
    {
        await _svc.ApplyAsync(Thread, "add", "sent", null); // the agent is free: nothing waits
        Assert.True(await _svc.TryHoldEmptyAsync(Thread, () => true));
        await new ChatQueueStore(_store).SaveAsync(Chat, [new ChatQueueItem { Id = "i", Text = "a", CreatedAt = _time.GetUtcNow() }]);
        _svc.Dispose();
        _held = _store.PathFor(ChatQueueStore.Kind, Chat);
        _svc = NewService();
        _svc.LoadRecovered();
        Assert.False(await _svc.TryHoldEmptyAsync(Chat, () => throw new InvalidOperationException("must not be asked")));
    }

    /// <summary>The same, with the thread's file held at start: by the time it is read, the chat has sent the message.</summary>
    [Fact]
    public async Task ACopyInAThreadsFile_ReadLate_IsNotSentAgain()
    {
        var id = await MoveFirstAsync();
        await new ChatQueueStore(_store).SaveAsync(Thread, [new ChatQueueItem { Id = id, Text = "a", CreatedAt = _time.GetUtcNow() }]);
        await _store.FlushAsync();
        _svc.Dispose();
        _agent.Running.Clear();
        _held = _store.PathFor(ChatQueueStore.Kind, Thread);
        using var next = NewService();
        next.LoadRecovered();
        await next.ApplyAsync(Chat, "resume", null, null);
        Assert.Equal(["a"], SentTo(Chat));

        _held = null;
        await Until(() =>
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            return !_store.Exists(ChatQueueStore.Kind, Thread);
        });
        await next.AdoptAsync("thread-2", Thread, contextRestored: true);
        Assert.Empty(next.Snapshot("thread-2").Items);
        Assert.Empty(SentTo("thread-2"));
    }

    /// <summary>Both files are held at start, and the chat's is read first: what the user decided there stays decided.</summary>
    [Fact]
    public async Task ACopyInAThreadsFile_ReadAfterTheChatsOwnLateFile_DoesNotComeBack()
    {
        var id = await MoveFirstAsync();
        await new ChatQueueStore(_store).SaveAsync(Thread, [new ChatQueueItem { Id = id, Text = "a", CreatedAt = _time.GetUtcNow() }]);
        await _store.FlushAsync();
        _svc.Dispose();
        _held = _store.PathFor(ChatQueueStore.Kind, Thread);
        _alsoHeld = _store.PathFor(ChatQueueStore.Kind, Chat);
        using var next = NewService();
        Assert.Equal(0, next.LoadRecovered());

        _alsoHeld = null;
        await Until(() =>
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            return next.Has(Chat) && !next.IsBehindForTests(Chat);
        });
        Assert.Equal(["a:uncertain", "b:queued"], Lines(next.Snapshot(Chat)));
        await next.ApplyAsync(Chat, "discard", null, id);

        _held = null;
        await Until(() =>
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            return !_store.Exists(ChatQueueStore.Kind, Thread);
        });
        Assert.Empty(next.Snapshot(Thread).Items);
    }

    [Fact]
    public async Task StopAndSendHere_WaitsUntilTheThreadsFileWasRead()
    {
        var id = await MoveFirstAsync();
        await _svc.ClaimThreadAsync(Chat, id);
        _agent.Running.Add(Thread); // so the message waits in the thread's own queue
        await _svc.TakeThreadAsync(Chat, id, FakeHost.Folder, Thread);
        await _store.FlushAsync();
        _svc.Dispose();
        _held = _store.PathFor(ChatQueueStore.Kind, Thread);
        using var next = NewService();
        next.LoadRecovered();
        await Assert.ThrowsAsync<ChatQueueRefusedException>(() => next.ApplyAsync(Chat, "threadBack", null, id));
        Assert.Equal(["b:queued"], Lines(next.Snapshot(Chat)));

        _held = null;
        await Until(() =>
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            return next.Has(Thread) && !next.IsBehindForTests(Thread);
        });
        await next.ReleaseHoldAsync(Thread, "none"); // once through its gate, so the late read has ended
        await next.ApplyAsync(Chat, "threadBack", null, id);
        Assert.Equal(["a:queued", "b:queued"], Lines(next.Snapshot(Chat)));
        Assert.Empty(next.Snapshot(Thread).Items);
    }

    [Fact]
    public async Task TheListOfThreads_SurvivesARestart_AndFollowsAThreadRestartedUnderAnotherId()
    {
        var id = await MoveFirstAsync();
        await _svc.ClaimThreadAsync(Chat, id);
        await _svc.TakeThreadAsync(Chat, id, FakeHost.Folder, Thread);
        await _store.FlushAsync();
        using var next = NewService();
        next.LoadRecovered();
        Assert.True(next.IsThread(Thread));
        await next.AdoptAsync("thread-2", Thread, contextRestored: true);
        Assert.Equal("thread-2", Assert.Single(next.Snapshot(Chat).Threads)["chatId"]);
    }

    [Fact]
    public async Task StopAndSendHere_StopsTheThreadFirst_ThenPutsTheMessageAtTheFront()
    {
        var id = await MoveFirstAsync();
        await _svc.ClaimThreadAsync(Chat, id);
        await _svc.TakeThreadAsync(Chat, id, FakeHost.Folder, Thread);
        var q = await _svc.ApplyAsync(Chat, "threadBack", null, id);
        Assert.Equal([Thread], _host.Stopped);
        Assert.Equal(["a:queued", "b:queued"], Lines(q));
        Assert.Empty(q.Threads);
    }

    [Fact]
    public async Task AThreadThatCannotBeStopped_KeepsItsMessage()
    {
        var id = await MoveFirstAsync();
        await _svc.ClaimThreadAsync(Chat, id);
        await _svc.TakeThreadAsync(Chat, id, FakeHost.Folder, Thread);
        _host.StopFails = new InvalidOperationException("stuck");
        await Assert.ThrowsAsync<ChatQueueRefusedException>(() => _svc.ApplyAsync(Chat, "threadBack", null, id));
        Assert.Equal(["b:queued"], Lines(_svc.Snapshot(Chat)));
        Assert.Single(_svc.Snapshot(Chat).Threads);
    }

    /// <summary>"Stop and send here" pressed again while the thread's own file cannot be deleted: nothing proves yet that its copy of the message is gone.</summary>
    [Fact]
    public async Task StopAndSendHere_PressedTwice_WaitsForTheThreadsFile_BothTimes()
    {
        var id = await MoveFirstAsync();
        await _svc.ClaimThreadAsync(Chat, id);
        _agent.Running.Add(Thread); // so the message waits in the thread's own queue
        await _svc.TakeThreadAsync(Chat, id, FakeHost.Folder, Thread);
        var inTheWay = Path.ChangeExtension(_store.PathFor(ChatQueueStore.Kind, Thread), ".archive"); // an emptied queue is deleted, not written
        Directory.CreateDirectory(inTheWay);
        for (var press = 0; press < 2; press++)
            await Assert.ThrowsAsync<ChatQueueRefusedException>(() => _svc.ApplyAsync(Chat, "threadBack", null, id));
        Assert.Equal(["b:queued"], Lines(_svc.Snapshot(Chat)));

        Directory.Delete(inTheWay);
        await _svc.ApplyAsync(Chat, "threadBack", null, id);
        Assert.Equal(["a:queued", "b:queued"], Lines(_svc.Snapshot(Chat)));
        Assert.DoesNotContain(new ChatQueueStore(_store).LoadAll(), c => c.ChatId == Thread && c.Items.Count > 0);
    }

    [Fact]
    public async Task AChatWithoutAThreadHost_Refuses()
    {
        using var acp = new ChatQueueService(_agent, null, (_, _, _) => { }, _time);
        await Assert.ThrowsAsync<ChatQueueRefusedException>(() => acp.ApplyAsync(Chat, "thread", "x", null));
        Assert.Empty(acp.Snapshot(Chat).Items);
    }
}
