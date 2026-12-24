using BeagleTerm.Agents;
using BeagleTerm.SessionServer;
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
    private TranscriptStore _store = null!;
    private ChatQueueService _svc = null!;

    public Task InitializeAsync()
    {
        _store = new TranscriptStore(_dir.Path);
        _svc = new(_agent, new ChatQueueStore(_store), (_, _, _) => { }, new FakeTimeProvider())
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
        public Task<ChatThreadPlace> CreateAsync(string chatId) => new TaskCompletionSource<ChatThreadPlace>().Task;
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
}
