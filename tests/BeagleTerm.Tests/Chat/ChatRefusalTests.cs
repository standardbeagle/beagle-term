using System.Text;
using BeagleTerm.Agents;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// A message Claude refused, signed out or out of its limit: back at the front of the queue, sent once after a sign-in or, when the user
/// chose that, after the limit's end, also by the next daemon. Fake agent, fake clock, real files.
/// </summary>
public sealed class ChatRefusalTests : IAsyncLifetime
{
    private const string Chat = "chat-1";
    private readonly TestTempDir _dir = TestTempDir.Create("chat-refusal");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly Agent _agent = new();
    private TranscriptStore _files = null!;
    private long _turn;

    public Task InitializeAsync() { _files = new TranscriptStore(_dir.Path); return Task.CompletedTask; }
    public async Task DisposeAsync() { await _files.DisposeAsync(); _dir.Dispose(); }

    private sealed class Agent : IChatQueueAgent
    {
        public volatile bool Running, Gone;
        private readonly List<string> _sent = [];
        public List<string> Sent { get { lock (_sent) return [.. _sent]; } }
        public bool IsTurnRunning(string chatId) => Running;
        public bool IsReady(string chatId) => !Gone;
        public bool HasPendingQuestion(string chatId) => false;
        public void Interrupt(string chatId) { }
        public void StartTurn(string chatId, string text, Action accepted)
        {
            if (Gone) throw new KeyNotFoundException("gone");
            Running = true;
            accepted();
            lock (_sent) _sent.Add(text);
        }
    }

    private ChatQueueService New() => new(_agent, new ChatQueueStore(_files), (_, _, _) => { }, _time);

    private Task Refuse(ChatQueueService queue, string text, string reason = ChatQueuePauses.LimitReached, DateTimeOffset? until = null)
    {
        _agent.Running = false;
        return queue.OnRefusedAsync(Chat, ++_turn, new ChatRefusal(reason, text, until));
    }

    private static List<string> Texts(ChatQueueService queue) => queue.Snapshot(Chat).Items.Select(i => (string)i["text"]!).ToList();

    private static async Task Until(Func<bool> done)
    {
        var end = DateTime.UtcNow + TestTimeouts.Hang;
        while (!done())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException();
            await Task.Delay(5);
        }
    }

    private DateTimeOffset InAnHour => _time.GetUtcNow() + TimeSpan.FromHours(1);

    /// <summary>The clock goes on in the steps the queue looks at it in; each look arms the next.</summary>
    private async Task Pass(TimeSpan time, Func<bool>? until = null)
    {
        for (var end = _time.GetUtcNow() + time; _time.GetUtcNow() < end;)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(1);
        }
        if (until is not null) await Until(() => { _time.Advance(TimeSpan.FromSeconds(30)); return until(); });
    }

    [Fact]
    public async Task ASignIn_SendsTheRefusedMessage_ThenTheRest_InTheUsersOrder()
    {
        using var queue = New();
        _agent.Running = true;
        await queue.ApplyAsync(Chat, "add", "typed later", null);
        await Refuse(queue, "refused", ChatQueuePauses.SignedOut);
        Assert.Equal(["refused", "typed later"], Texts(queue));
        Assert.Equal("signed-out", queue.Snapshot(Chat).Refusal!["why"]);

        await queue.OnSignedInAsync(_ => false); // another account's folder
        Assert.Empty(_agent.Sent);
        await queue.OnSignedInAsync(id => id == Chat);
        await queue.OnSignedInAsync(id => id == Chat); // a second window's
        Assert.Equal(["refused"], _agent.Sent);
        Assert.Null(queue.Snapshot(Chat).Refusal);
        _agent.Running = false;
        await queue.OnTurnEndedAsync(Chat, ++_turn, AgentTurnOutcomes.Done);
        Assert.Equal(["refused", "typed later"], _agent.Sent);
    }

    [Fact]
    public async Task WithoutTheUsersChoice_TheLimitsEndSendsNothing()
    {
        using var queue = New();
        await Refuse(queue, "refused", until: InAnHour);
        Assert.Equal(false, queue.Snapshot(Chat).Refusal!["goesOn"]);
        await Pass(TimeSpan.FromHours(1), () => queue.Snapshot(Chat).Paused == ChatQueuePauses.LimitOver);
        Assert.Empty(_agent.Sent);
        await queue.ApplyAsync(Chat, "resume", null, null);
        Assert.Equal(["refused"], _agent.Sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ByChoice_ItGoesOnAtTheLimitsEnd_NotBefore_UnlessTakenBack(bool takenBack)
    {
        using var queue = New();
        await Refuse(queue, "refused", until: InAnHour);
        await queue.ApplyAsync(Chat, "limitWait", "on", null);
        if (takenBack) await queue.ApplyAsync(Chat, "limitWait", "off", null);
        await Pass(TimeSpan.FromMinutes(59));
        Assert.Empty(_agent.Sent);
        Assert.Equal(["refused"], Texts(queue));
        await Pass(TimeSpan.FromMinutes(1), () => takenBack ? queue.Snapshot(Chat).Refusal is null : _agent.Sent.Count > 0);
        Assert.Equal(takenBack ? [] : ["refused"], _agent.Sent);
    }

    [Fact]
    public async Task TheChoice_SurvivesTheDaemon_AndTheMessageWaitsForTheAgent()
    {
        using (var before = New())
        {
            await Refuse(before, "refused", until: InAnHour);
            await before.ApplyAsync(Chat, "limitWait", "on", null);
        }
        _agent.Gone = true;
        using var after = New();
        Assert.Equal(1, after.LoadRecovered());
        Assert.Equal(true, after.Snapshot(Chat).Refusal!["goesOn"]);
        await Pass(TimeSpan.FromHours(1), () => after.Snapshot(Chat).Refusal is null);
        Assert.Equal(["refused"], Texts(after));
        _agent.Gone = false;
        await after.AdoptAsync("chat-2", Chat, contextRestored: true);
        Assert.Equal(["refused"], _agent.Sent);
    }

    [Fact]
    public async Task ARefusalAgain_AsksTheUserAgain()
    {
        using var queue = New();
        await Refuse(queue, "refused", until: InAnHour);
        await queue.ApplyAsync(Chat, "limitWait", "on", null);
        await Refuse(queue, "refused too", until: InAnHour);
        Assert.Equal(["refused", "refused too"], Texts(queue));
        Assert.Equal(false, queue.Snapshot(Chat).Refusal!["goesOn"]);
    }

    [Fact]
    public async Task WithoutAnEnd_ThereIsNothingToWaitFor()
    {
        using var queue = New();
        await Refuse(queue, "refused");
        await Assert.ThrowsAsync<ChatQueueRefusedException>(() => queue.ApplyAsync(Chat, "limitWait", "on", null));
        Assert.Null(queue.Snapshot(Chat).Refusal!["until"]);
    }

    [Fact]
    public async Task AQueueTheUserHadStopped_SendsTheRefusedMessageOnly_AndStaysStopped()
    {
        using var queue = New();
        _agent.Running = true;
        await queue.ApplyAsync(Chat, "add", "held", null);
        await queue.OnUserStopAsync(Chat);
        var stopped = queue.Snapshot(Chat).Paused;
        Assert.NotNull(stopped);
        await Refuse(queue, "refused", ChatQueuePauses.SignedOut);
        await queue.OnSignedInAsync(_ => true);
        Assert.Equal(["refused"], _agent.Sent);
        _agent.Running = false;
        await queue.OnTurnEndedAsync(Chat, ++_turn, AgentTurnOutcomes.Done);
        Assert.Equal(["refused"], _agent.Sent);
        Assert.Equal(stopped, queue.Snapshot(Chat).Paused);
    }

    /// <summary>What the user stopped stays stopped; what was refused still goes, all of it, when the chat can take it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AQueueTheUserHadStopped_SendsAllThatWasRefused_AlsoAfterAnUpgradeHeldIt(bool upgrade)
    {
        using var queue = New();
        _agent.Running = true;
        await queue.ApplyAsync(Chat, "add", "held", null);
        await queue.OnUserStopAsync(Chat);
        await Refuse(queue, "first", ChatQueuePauses.SignedOut);
        await Refuse(queue, "second", ChatQueuePauses.SignedOut);
        var held = upgrade;
        queue.UpgradeHolds = () => held;
        await queue.OnSignedInAsync(_ => true);
        if (upgrade)
        {
            Assert.Empty(_agent.Sent);
            held = false;
            _time.Advance(queue.UpgradeRecheck);
            await Until(() => _agent.Sent.Count > 0);
        }
        _agent.Running = false;
        await queue.OnTurnEndedAsync(Chat, ++_turn, AgentTurnOutcomes.Done);
        _agent.Running = false;
        await queue.OnTurnEndedAsync(Chat, ++_turn, AgentTurnOutcomes.Done);
        Assert.Equal(["first", "second"], _agent.Sent);
        Assert.Equal(["held"], Texts(queue));
    }

    [Fact]
    public async Task TheOrderOfWhatWasRefused_SurvivesTheDaemon()
    {
        using (var before = New())
        {
            _agent.Running = true;
            await before.ApplyAsync(Chat, "add", "typed later", null);
            await Refuse(before, "first", ChatQueuePauses.SignedOut);
        }
        using var after = New();
        after.LoadRecovered();
        await Refuse(after, "second", ChatQueuePauses.SignedOut);
        Assert.Equal(["first", "second", "typed later"], Texts(after));
    }

    [Fact]
    public void AnErrorClaudeGotOver_IsNoRefusal()
    {
        var turn = new ClaudeTurnSoFar { Message = "hello", Refused = ("authentication_failed", "") };
        turn.Works();
        Assert.Null(turn.Refusal(null, _time.GetUtcNow()));
    }

    // ---- what the stream says ---------------------------------------------------------------------------------------------------

    private static ClaudeFact? Read(string line, bool input = false) => ClaudeStreamFacts.Read(Encoding.UTF8.GetBytes(line), input);

    [Fact]
    public void TheClisOwnMessage_IsNoAnswer()
    {
        Assert.Equal(new ClaudeFact(ClaudeFactKind.Refused, "Not logged in · Please run /login", "authentication_failed"),
            Read("""{"type":"assistant","message":{"content":[{"type":"text","text":"Not logged in · Please run /login"}]},"error":"authentication_failed"}"""));
        Assert.Equal(new ClaudeFact(ClaudeFactKind.Limit, "rejected", "1777640400000"),
            Read("""{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","resetsAt":1777640400,"rateLimitType":"five_hour"}}"""));
        Assert.Equal(new ClaudeFact(ClaudeFactKind.Acted, null), Read("""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t","input":{}}]}}"""));
        Assert.Null(Read("""{"type":"assistant","message":{"content":[{"type":"thinking","thinking":"hm"}]}}"""));
        Assert.Equal(new ClaudeFact(ClaudeFactKind.Prompt, "look", ClaudeStreamFacts.MoreThanText),
            Read("""{"type":"user","message":{"content":[{"type":"image","source":{}},{"type":"text","text":"look"}]}}""", input: true));
    }

    [Theory]
    [InlineData("authentication_failed", "Failed to authenticate", false, ChatQueuePauses.SignedOut)]
    [InlineData("unknown", "Not logged in · Please run /login", false, ChatQueuePauses.SignedOut)]
    [InlineData("rate_limit", "Something new", true, ChatQueuePauses.LimitReached)]
    [InlineData("rate_limit", "Server is temporarily limiting requests", false, null)]
    [InlineData("server_error", "Overloaded", true, null)]
    public void OnlyASignInOrAUsedUpLimit_IsARefusal(string error, string words, bool limitKnown, string? reason)
    {
        var turn = new ClaudeTurnSoFar { Message = "hello", Refused = (error, words) };
        Assert.Equal(reason, turn.Refusal(limitKnown ? InAnHour : null, _time.GetUtcNow())?.Reason);
    }

    [Fact]
    public void ATurnThatHadWorked_IsGoneOnWith_NotStartedAgain()
    {
        ChatRefusal? Of(string? message, bool worked)
        {
            var turn = new ClaudeTurnSoFar { Message = message };
            if (worked) turn.Works();
            turn.Refused = ("authentication_failed", "");
            return turn.Refusal(null, _time.GetUtcNow());
        }
        Assert.Equal("hello", Of("hello", false)!.Text);
        Assert.Equal(ClaudeTurnSoFar.GoOn, Of("hello", true)!.Text);
        Assert.Equal(ClaudeTurnSoFar.GoOn, Of(null, false)!.Text); // it had a picture
    }
}
