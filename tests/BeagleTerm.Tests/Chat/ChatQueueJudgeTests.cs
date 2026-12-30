using BeagleTerm.Agents;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.StateSummary;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// The judge's marks on a chat's waiting messages: an answer only ever marks a message that still waits, unchanged
/// (docs/design/chat-threads.md §3). The model is a fake whose answers the test gives.
/// </summary>
public sealed class ChatQueueJudgeTests : IAsyncLifetime
{
    private const string Chat = "chat-1";
    private const string New = """{"to":"new","title":"Release changelog"}""";
    private const string Here = """{"to":"here"}""";
    private const string Changelog = "write a changelog for the last release";
    private const string Icons = "make new icons for the toolbar buttons";

    private readonly TestTempDir _dir = TestTempDir.Create("chat-judge");
    private readonly Agent _agent = new();
    private readonly Model _model = new();
    private readonly Host _host = new();
    private readonly ThreadJudgeCounts _counts = new(null);
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Id, ChatQueueSnapshot Queue)> _published = new();
    private TranscriptStore _store = null!;
    private ChatQueueService _svc = null!;

    public Task InitializeAsync()
    {
        _store = new TranscriptStore(_dir.Path);
        _svc = new(_agent, new ChatQueueStore(_store), (id, queue, _) => _published.Enqueue((id, queue)), new FakeTimeProvider())
        {
            ThreadHost = _host,
            ThreadStore = new ChatThreadStore(_store),
            Judge = new ThreadJudge(_model),
            JudgeCounts = _counts,
        };
        _agent.Running.Add(Chat);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _svc.Dispose();
        await _store.DisposeAsync();
        _dir.Dispose();
    }

    private sealed class Agent : IChatQueueAgent
    {
        public readonly HashSet<string> Running = [];
        public readonly List<string> Given = [];
        public bool Asks;
        public bool IsTurnRunning(string chatId) => Running.Contains(chatId);
        public bool HasPendingQuestion(string chatId) => Asks;
        public void StartTurn(string chatId, string text, Action accepted) { Running.Add(chatId); accepted(); Given.Add(text); }
        public void Interrupt(string chatId) { }
        public ChatRecent RecentOf(string chatId) => ChatRecent.None.WithMessage("fix the login form").WithAnswer("Working on the form.");
    }

    private sealed class Host : IChatThreadHost
    {
        public bool Can = true;
        public Task<bool> CanCreateAsync(string chatId) => Task.FromResult(Can);
        public string? Refuses;
        public Task<ChatThreadPlace> CreateAsync(string chatId) => Refuses is { } why
            ? Task.FromException<ChatThreadPlace>(new ChatQueueRefusedException(why)) : new TaskCompletionSource<ChatThreadPlace>().Task;
        public Task DiscardAsync(ChatThreadPlace place) => Task.CompletedTask;
        public Task StopAsync(string chatId) => Task.CompletedTask;
        public Task<ChatThreadChanges?> ChangesAsync(string root, string baseSha) => Task.FromResult<ChatThreadChanges?>(null);
    }

    private sealed class Model : IStateModel
    {
        private readonly List<(string Prompt, TaskCompletionSource<string?> Answer)> _asked = [];
        string IStateModel.Model => "fake";
        public int Count { get { lock (_asked) return _asked.Count; } }
        public string PromptOf(int i) { lock (_asked) return _asked[i].Prompt; }
        public void Answer(int i, string? text) { lock (_asked) _asked[i].Answer.SetResult(text); }
        public Task<string?> AskAsync(string system, string prompt, CancellationToken ct)
        {
            var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_asked) _asked.Add((prompt, answer));
            return answer.Task;
        }
    }

    private static async Task Until(Func<bool> done)
    {
        using var hang = TestTimeouts.HangToken();
        while (!done()) await Task.Delay(10, hang.Token);
    }

    private async Task<string> Add(string text)
    {
        var q = await _svc.ApplyAsync(Chat, "add", text, null);
        return (string)q.Items[^1]["id"]!;
    }

    private object? Mark(int index) => _svc.Snapshot(Chat).Items[index]["suggested"];

    /// <summary>One waiting message, marked. Its id.</summary>
    private async Task<string> Marked()
    {
        var id = await Add(Changelog);
        await Until(() => _model.Count == 1);
        _model.Answer(0, New);
        await Until(() => Mark(0) is not null);
        return id;
    }

    /// <summary>Waits until the answer already given was dealt with: the next message is asked about only after it.</summary>
    private async Task AnswerIsDone(int asked)
    {
        await Add(Icons);
        await Until(() => _model.Count == asked + 1);
    }

    [Fact]
    public async Task ADraft_IsOnlyAskedAbout_AndLeavesNoTrace()
    {
        _agent.Running.Remove(Chat); // an idle chat too
        var hint = _svc.DraftTitleAsync(Chat, Changelog, CancellationToken.None);
        await Until(() => _model.Count == 1);
        Assert.Contains(Changelog, _model.PromptOf(0));
        Assert.Contains("fix the login form", _model.PromptOf(0));
        _model.Answer(0, New);
        Assert.Equal("Release changelog", await hint.WaitAsync(TestTimeouts.Hang));
        Assert.False(_svc.Has(Chat));
        Assert.Empty(_published);
        Assert.Empty(_agent.Given);

        var here = _svc.DraftTitleAsync(Chat, Icons, CancellationToken.None);
        await Until(() => _model.Count == 2);
        _model.Answer(1, """{"to":"unsure"}""");
        Assert.Null(await here.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task ADraft_IsNotAskedAbout_WhereNothingWouldMove()
    {
        Assert.Null(await _svc.DraftTitleAsync(Chat, "yes do that one", CancellationToken.None));
        _agent.Asks = true;
        Assert.Null(await _svc.DraftTitleAsync(Chat, Changelog, CancellationToken.None));
        _agent.Asks = false;
        _host.Can = false;
        Assert.Null(await _svc.DraftTitleAsync(Chat, Changelog, CancellationToken.None));
        _host.Can = true;
        _svc.JudgeModeOf = _ => ThreadJudgeModes.Off;
        Assert.Null(await _svc.DraftTitleAsync(Chat, Changelog, CancellationToken.None));
        Assert.Equal(0, _model.Count);
    }

    [Fact]
    public async Task ADraftTypedOver_StopsItsQuestion_AndIsNoFailure()
    {
        for (var i = 0; i < ThreadJudge.MaxFailures; i++)
        {
            using var typedOn = new CancellationTokenSource();
            var hint = _svc.DraftTitleAsync(Chat, Changelog, typedOn.Token);
            await Until(() => _model.Count == i + 1);
            typedOn.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hint.WaitAsync(TestTimeouts.Hang));
        }
        Assert.True(_svc.Judge!.Available);
    }

    [Fact]
    public async Task SeparateWork_IsMarked_AndStillSentHereWhenItsTurnComes()
    {
        await Marked();
        Assert.Equal("Release changelog", Mark(0));
        _agent.Running.Remove(Chat);
        await _svc.OnTurnEndedAsync(Chat, 1, AgentTurnOutcomes.Done);
        Assert.Equal([Changelog], _agent.Given);
        Assert.Equal((1, 1, 1), (_counts[ThreadJudgeCounts.Judged], _counts[ThreadJudgeCounts.Marked], _counts[ThreadJudgeCounts.Ignored]));
    }

    [Fact]
    public async Task OneAtATime_InOrder_AndWhatStaysAheadIsPartOfTheTalk()
    {
        await Add(Changelog);
        await Add(Icons);
        await Until(() => _model.Count == 1);
        Assert.Contains($"<new_message>{Changelog}</new_message>", _model.PromptOf(0));
        _model.Answer(0, Here);
        await Until(() => _model.Count == 2);
        Assert.Contains($"- {Changelog}\n", _model.PromptOf(1));
        Assert.Contains($"<new_message>{Icons}</new_message>", _model.PromptOf(1));
        Assert.Null(Mark(0));
    }

    [Fact]
    public async Task ALateAnswer_DoesNotTouchAMessageAlreadySent()
    {
        await Add(Changelog);
        await Until(() => _model.Count == 1);
        _agent.Running.Remove(Chat);
        await _svc.OnTurnEndedAsync(Chat, 1, AgentTurnOutcomes.Done);
        Assert.Equal([Changelog], _agent.Given);
        _model.Answer(0, New);
        await AnswerIsDone(1);
        Assert.Null(Mark(0));
        Assert.Equal(0, _counts[ThreadJudgeCounts.Marked]);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("thread")]
    public async Task ALateAnswer_DoesNotTouchAMessageTheUserDecidedAbout(string op)
    {
        var id = await Add(Changelog);
        await Until(() => _model.Count == 1);
        await _svc.ApplyAsync(Chat, op, op == "edit" ? "write a changelog for this release only" : null, id);
        if (op == "thread") await _svc.ApplyAsync(Chat, "threadUndo", null, id);
        _model.Answer(0, New);
        await AnswerIsDone(1);
        Assert.Null(Mark(0));
        Assert.Equal(0, _counts[ThreadJudgeCounts.Marked]);
    }

    [Fact]
    public async Task FollowedAndUndone_IsCounted_AndNotAskedAgain()
    {
        var id = await Marked();
        await _svc.ApplyAsync(Chat, "thread", null, id);
        await _svc.ApplyAsync(Chat, "threadUndo", null, id);
        Assert.Null(Mark(0));
        Assert.Equal((1, 1), (_counts[ThreadJudgeCounts.Accepted], _counts[ThreadJudgeCounts.Undone]));
        await AnswerIsDone(1);
        Assert.Contains(Icons, _model.PromptOf(1));
    }

    [Fact]
    public async Task KeepHere_TakesTheMarkAway()
    {
        var id = await Marked();
        await _svc.ApplyAsync(Chat, "keepHere", null, id);
        Assert.Null(Mark(0));
        Assert.Equal(1, _counts[ThreadJudgeCounts.Kept]);
    }

    [Fact]
    public async Task AMessageItLeftAlone_MovedByTheUser_IsAMiss()
    {
        var id = await Add(Changelog);
        await Until(() => _model.Count == 1);
        _model.Answer(0, Here);
        await Until(() => _counts[ThreadJudgeCounts.Judged] == 1);
        await _svc.ApplyAsync(Chat, "thread", null, id);
        Assert.Equal(1, _counts[ThreadJudgeCounts.Missed]);
    }

    [Fact]
    public async Task NothingIsAsked_WhileTheAgentAsks_NorWhereNoThreadCouldStart()
    {
        _agent.Asks = true;
        await Add(Changelog);
        _agent.Asks = false;
        _host.Can = false;
        await Add(Icons);
        _host.Can = true;
        await Add("translate the settings page to German");
        await Until(() => _model.Count == 1);
        Assert.Contains("<new_message>translate", _model.PromptOf(0));
    }

    private sealed class NoRoom : IThreadSlots
    {
        public string? TryTake(string key) => "no room";
        public void Hold(string processId) { }
        public void HandOver(string key, string processId) { }
        public void Free(string key) { }
        public void KeepLive(Func<string, bool> lives) { }
        public BacklogSlot? RestOf(string processId) => null;
        public void KeepRest(string processId, BacklogSlot? slot) { }
        public bool KeepsRest(string processId) => false;
        public Task ServingAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<IBacklogGrant?> BookAsync(CancellationToken ct) => Task.FromResult<IBacklogGrant?>(null);
    }

    /// <summary>A project that moves by itself, and the answer "new" to its one waiting message.</summary>
    private async Task<string> AutoAnswered()
    {
        _svc.JudgeModeOf = _ => ThreadJudgeModes.Auto;
        var id = await Add(Changelog);
        await Until(() => _model.Count == 1);
        _model.Answer(0, New);
        await Until(() => _counts[ThreadJudgeCounts.Moved] == 1 && !_svc.IsJudging(Chat));
        return id;
    }

    [Fact]
    public async Task InAuto_SeparateWorkMovesByItself_AndUndoKeepsItHereForGood()
    {
        var id = await AutoAnswered();
        var item = Assert.Single(_svc.Snapshot(Chat).Items);
        Assert.Equal((ChatQueueStates.Moving, "Release changelog"), (item["state"], item["auto"]));

        await _svc.ApplyAsync(Chat, "threadUndo", null, id);
        item = Assert.Single(_svc.Snapshot(Chat).Items);
        Assert.Equal((ChatQueueStates.Queued, null, null), (item["state"], item["auto"], item["suggested"]));
        Assert.Equal(1, _counts[ThreadJudgeCounts.Undone]);
        Assert.Equal(1, _model.Count);
        Assert.Null(_svc.Snapshot(Chat).Paused);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InAuto_AMoveThatCannotBeMade_LeavesAMark_AndPausesNothing(bool noRoom)
    {
        if (noRoom) _svc.Slots = new NoRoom();
        else _host.Refuses = "no folder";
        await AutoAnswered();
        await Until(() => Mark(0) is not null);
        var queue = _svc.Snapshot(Chat);
        Assert.Equal((ChatQueueStates.Queued, null), (queue.Items[0]["state"], queue.Items[0]["auto"]));
        Assert.Null(queue.Paused);
        _agent.Running.Remove(Chat);
        await _svc.ApplyAsync(Chat, "resume", null, null);
        Assert.Equal([Changelog], _agent.Given);
    }

    /// <summary>A chat that just started has no queue: the windows hear of the choice all the same, and it can still take one over.</summary>
    [Fact]
    public async Task AChatWithoutAQueue_IsAnnounced_AndCanStillTakeOverOne()
    {
        await Add(Changelog);
        _svc.AnnounceJudge("new-chat");
        await Until(() => _published.Any(p => p.Id == "new-chat"));
        Assert.Equal(ThreadJudgeModes.Ask, _published.Last(p => p.Id == "new-chat").Queue.Judge!["mode"]);
        await _svc.AdoptAsync("new-chat", Chat, contextRestored: true);
        // Taken over, and sent at once: the new chat is idle.
        Assert.Equal([Changelog], _agent.Given);
    }

    [Fact]
    public async Task Off_AsksNothing_AndTakesTheMarksAway()
    {
        var mode = ThreadJudgeModes.Ask;
        _svc.JudgeModeOf = _ => mode;
        _svc.SetJudgeMode = (_, to) => { mode = to; return true; };
        await Marked();
        var queue = await _svc.ApplyAsync(Chat, "judgeMode", ThreadJudgeModes.Off, null);
        Assert.Equal(ThreadJudgeModes.Off, queue.Judge!["mode"]);
        Assert.Null(queue.Items[0]["suggested"]);
        await Add(Icons);
        Assert.Equal(1, _model.Count);
        await Assert.ThrowsAsync<ChatQueueRefusedException>(() => _svc.ApplyAsync(Chat, "judgeMode", "always", null));
    }

    [Fact]
    public async Task AfterThreeFailures_TheQueueSaysUntilWhenNothingIsJudged()
    {
        Assert.Null(_svc.Snapshot(Chat).Judge!["restsUntil"]);
        for (var i = 0; i < ThreadJudge.MaxFailures; i++)
        {
            await Add($"{Changelog} number {i}");
            await Until(() => _model.Count == i + 1);
            _model.Answer(i, null);
        }
        await Until(() => _svc.Snapshot(Chat).Judge!["restsUntil"] is not null);
    }

    [Fact]
    public void AProjectsChoice_IsKept_AndGoesBeforeTheWindowsSetting()
    {
        var path = Path.Combine(_dir.Path, "modes", ThreadJudgeModes.FileName);
        Assert.True(new ThreadJudgeModes(path).Set("origin:a", ThreadJudgeModes.Off));
        var modes = new ThreadJudgeModes(path);
        // The project gets another key: nothing of it goes to a model there either, unless the user chose so.
        modes.MoveProject("origin:a", "origin:moved");
        Assert.Equal(ThreadJudgeModes.Off, new ThreadJudgeModes(path).Get("origin:moved", ThreadJudgeModes.Ask));
        Assert.True(modes.Set("origin:moved", ThreadJudgeModes.Auto));
        modes.MoveProject("origin:a", "origin:moved");
        Assert.Equal(ThreadJudgeModes.Auto, modes.Get("origin:moved", null));
        Assert.Equal(ThreadJudgeModes.Off, modes.Get("origin:a", ThreadJudgeModes.Auto));
        Assert.Equal(ThreadJudgeModes.Auto, modes.Get("origin:b", ThreadJudgeModes.Auto));
        Assert.Equal(ThreadJudgeModes.Ask, modes.Get(null, "sometimes"));
        Assert.False(modes.Set(null, ThreadJudgeModes.Off));
    }
}
