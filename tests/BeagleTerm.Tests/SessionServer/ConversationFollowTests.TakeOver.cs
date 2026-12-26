using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Following;

/// <summary>
/// Another agent goes on with the work of one that ended (<see cref="ConversationFollow.AskToTakeOver"/>): it gets nothing for
/// saying so, and everything once the user pressed "Give them". tests/Statewalk/models/checked/questions-taken-over.kdl has the
/// orders; these walk each of them over the requests the agent and the window send.
/// </summary>
public sealed partial class ConversationFollowTests
{
    private Task<JsonElement> DeclareAsync(Rig rig, string name, string question) =>
        rig.CallAsync(rig.Posts, P(name), "notice.takeOver", new { id = question });

    private static Post? Card(Rig rig) => rig.Posts.Store.List(filter: ConversationFollow.IsTakeOver).SingleOrDefault();

    private static async Task PressAsync(Rig rig, string action)
    {
        Result(await rig.CallAsync(rig.Posts, null, "notice.action", new { id = Card(rig)!.Id, actionId = action }));
        await rig.PassAsync();
    }

    /// <summary>"old" asked two questions and ended; "next" runs a conversation of its own in another folder.</summary>
    private async Task<(Rig Rig, string First, string Second)> EndedAskerAsync()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        var first = await AskAsync(rig, "old", "Which region?");
        var second = await AskAsync(rig, "old", "Which size?");
        await SendAsync(rig, "old", "from a peer");
        await rig.EndAsync(P("old"));
        await StartInAsync(rig, "next", "/other", "--session-id", OtherUuid);
        return (rig, first, second);
    }

    [Fact]
    public async Task SayingThatItGoesOn_GivesNothing_AndAsksTheUserNamingBoth()
    {
        var (rig, first, second) = await EndedAskerAsync();
        Result(await AnswerAsync(rig, first));

        var reply = Result(await DeclareAsync(rig, "next", second));
        await rig.PassAsync();

        Assert.Equal(Card(rig)!.Id, reply.GetProperty("noticeId").GetString());
        var card = Card(rig)!;
        Assert.StartsWith("Give 1 open question of \u201C", card.Title);
        Assert.Contains("(terminal ", card.Title);
        Assert.Contains("/src", card.Body);
        Assert.Contains("/other", card.Body);
        Assert.Contains("Which size?", card.Body);
        Assert.DoesNotContain("Which region?", card.Body);
        Assert.Contains("1 answer and 1 message", card.Body);
        Assert.Empty(await ReadAllAsync(rig, "next"));
        Assert.Empty(await HearAsync(rig, "next"));
        Assert.Equal(P("old"), rig.Posts.Store.Get(second)!.From.ProcessId);
        // Asked again: the same card.
        Assert.Equal(card.Id, Result(await DeclareAsync(rig, "next", first)).GetProperty("noticeId").GetString());
    }

    [Fact]
    public async Task NoProcessCanPressIt()
    {
        var (rig, first, _) = await EndedAskerAsync();
        Result(await DeclareAsync(rig, "next", first));

        var refused = await rig.CallAsync(rig.Posts, P("next"), "notice.action", new { id = Card(rig)!.Id, actionId = ConversationFollow.ActGive });
        await rig.PassAsync();

        Assert.True(refused.TryGetProperty("error", out _));
        Assert.Equal(P("old"), rig.Posts.Store.Get(first)!.From.ProcessId);
    }

    [Fact]
    public async Task AfterGiveThem_TheOtherAgentHasTheQuestionsTheAnswersAndTheMail_Once()
    {
        var (rig, first, second) = await EndedAskerAsync();
        Result(await AnswerAsync(rig, first));
        Result(await DeclareAsync(rig, "next", second));

        Assert.NotNull(Notice(rig));
        await PressAsync(rig, ConversationFollow.ActGive);
        await rig.PassAsync();

        Assert.Null(Notice(rig)); // nothing waits for the first to be resumed
        Assert.Empty(Card(rig)!.Actions);
        var mail = await ReadAllAsync(rig, "next");
        Assert.Equal(2, mail.Length);
        Assert.Contains("from a peer", mail);
        var told = Assert.Single(mail, m => m.StartsWith("The user gave you", StringComparison.Ordinal));
        Assert.Contains($"bctl notice wait {first}", told);
        Assert.Contains($"\"Which size?\" ({second})", told);
        Assert.Single(await HearAsync(rig, "next"));
        Result(await AnswerAsync(rig, second, "no"));
        Assert.Equal(rig.Posts.Store.Get(second)!.AnswerThread, Assert.Single(await HearAsync(rig, "next")).GetProperty("surfaceId").GetString());

        // The conversation they came from is resumed later: they are the other's.
        await StartAsync(rig, "again", "--resume", Uuid);
        Assert.Empty(await ReadAllAsync(rig, "again"));
        Assert.Empty(await HearAsync(rig, "again"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANo_OrAClearedCard_MovesNothing_IsTold_AndIsNotAskedAgain(bool pressed)
    {
        var (rig, first, _) = await EndedAskerAsync();
        Result(await DeclareAsync(rig, "next", first));

        if (pressed) await PressAsync(rig, ConversationFollow.ActKeep);
        else
        {
            Result(await rig.CallAsync(rig.Posts, null, "notice.dismiss", new { ids = new[] { Card(rig)!.Id } }));
            await rig.PassAsync();
        }
        await rig.PassAsync();

        Assert.StartsWith("The user does not give you", Assert.Single(await ReadAllAsync(rig, "next")));
        Assert.Equal(P("old"), rig.Posts.Store.Get(first)!.From.ProcessId);
        Assert.Equal("asked-before", Reason(await DeclareAsync(rig, "next", first)));
        await StartAsync(rig, "again", "--resume", Uuid);
        Assert.Equal(["from a peer"], await ReadAsync(rig, "again"));
    }

    [Fact]
    public async Task WhenTheFirstAgentIsResumed_TheCardGoes_AndItHasItsQuestions()
    {
        var (rig, first, _) = await EndedAskerAsync();
        Result(await DeclareAsync(rig, "next", first));

        await StartAsync(rig, "again", "--resume", Uuid);

        Assert.Null(Card(rig));
        Assert.Equal(P("again"), rig.Posts.Store.Get(first)!.From.ProcessId);
        Assert.StartsWith("Nothing waits for", Assert.Single(await ReadAllAsync(rig, "next")));
    }

    [Fact]
    public async Task AYesThatComesAfterTheFirstAgentWasResumed_GivesNothing_AndSaysSo()
    {
        var (rig, first, _) = await EndedAskerAsync();
        Result(await DeclareAsync(rig, "next", first));
        // Resumed and pressed before any pass saw either.
        rig.Follow.Freeze();
        rig.Follow.Seen(P("again"), ClaudeResumeArgv.ForNamedSession(["claude", "--resume", Uuid], "/src"));
        rig.Run(P("again"), "again", "claude");
        await PressAsync(rig, ConversationFollow.ActGive);
        rig.Follow.Thaw();
        await rig.PassAsync();
        await rig.PassAsync();

        Assert.Equal(P("again"), rig.Posts.Store.Get(first)!.From.ProcessId);
        Assert.Equal("The questions were not given", Card(rig)!.Title);
        Assert.Contains("had been resumed by then", Assert.Single(await ReadAllAsync(rig, "next")));
    }

    [Fact]
    public async Task WhenTheOtherAgentEnds_TheCardGoes_AndTheQuestionsAreStillKept()
    {
        var (rig, first, _) = await EndedAskerAsync();
        Result(await DeclareAsync(rig, "next", first));
        await rig.EndAsync(P("next"));

        Assert.Null(Card(rig));
        Assert.True(PostStore.StillWaits(rig.Posts.Store.Get(first)!));
        Assert.Equal(P("old"), rig.Posts.Store.Get(first)!.From.ProcessId);
    }

    /// <summary>The next daemon over the same files finds the press and finishes it: the card is the record.</summary>
    [Fact]
    public async Task AYesPressedJustBeforeAnotherDaemonTakesOver_IsCarriedOutByIt()
    {
        var (rig, first, _) = await EndedAskerAsync();
        Result(await DeclareAsync(rig, "next", first));
        rig.Follow.Freeze();
        await PressAsync(rig, ConversationFollow.ActGive);
        Assert.Equal(P("old"), rig.Posts.Store.Get(first)!.From.ProcessId);

        var later = Daemon();
        later.Run(P("next"), "next", "claude");
        await later.PassAsync();
        await later.PassAsync();

        Assert.Equal(P("next"), later.Posts.Store.Get(first)!.From.ProcessId);
    }

    /// <summary>"Mark read" takes the card off the list and decides nothing: it can still be pressed, and the agent goes on.</summary>
    [Fact]
    public async Task ACardPutAside_IsNotANo()
    {
        var (rig, first, _) = await EndedAskerAsync();
        Result(await DeclareAsync(rig, "next", first));

        Result(await rig.CallAsync(rig.Posts, null, "post.read", new { ids = new[] { Card(rig)!.Id }, clear = true }));
        await rig.PassAsync();
        await rig.PassAsync();
        Assert.StartsWith("The user put your request aside", Assert.Single(await ReadAllAsync(rig, "next")));
        Assert.Equal("put-aside", Reason(await DeclareAsync(rig, "next", first)));

        await PressAsync(rig, ConversationFollow.ActGive);
        await rig.PassAsync();
        Assert.Equal(P("next"), rig.Posts.Store.Get(first)!.From.ProcessId);
        Assert.Contains(await ReadAllAsync(rig, "next"), m => m.StartsWith("The user gave you", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(ConversationFollow.ActGive, ConversationFollow.ActKeep)]
    [InlineData(ConversationFollow.ActKeep, ConversationFollow.ActGive)]
    public async Task ADecidedCard_TakesNoOtherPress(string pressed, string later)
    {
        var (rig, first, _) = await EndedAskerAsync();
        Result(await DeclareAsync(rig, "next", first));
        await PressAsync(rig, pressed);
        await rig.PassAsync();
        var owner = rig.Posts.Store.Get(first)!.From.ProcessId;

        Assert.Equal("not-found", Reason(await rig.CallAsync(rig.Posts, null, "notice.action", new { id = Card(rig)!.Id, actionId = later })));
        await rig.PassAsync();

        Assert.Equal(pressed, Card(rig)!.Pressed!.ActionId);
        Assert.Equal(owner, rig.Posts.Store.Get(first)!.From.ProcessId);
    }

    /// <summary>Some mail is on its way to a reader, so the first try moves only the rest. Whatever happens then, the yes stands.</summary>
    [Fact]
    public async Task AHandOverThatWasHalfDone_IsFinished_AndNeverCalledOff()
    {
        var (rig, first, reader) = await HalfGivenAsync();
        Assert.StartsWith("Giving what waits for", Card(rig)!.Title);
        Assert.Equal("not-found", Reason(await rig.CallAsync(rig.Posts, null, "notice.action", new { id = Card(rig)!.Id, actionId = ConversationFollow.ActKeep })));

        rig.Messages.CleanupClient(reader.Id);
        await rig.PassAsync();
        await rig.PassAsync();
        Assert.Equal("ambient", Card(rig)!.Demand);
        Assert.Contains("has what waited for", Card(rig)!.Title);
        var mail = await ReadAllAsync(rig, "next");
        Assert.Contains("one", mail);
        Assert.Single(mail, m => m.StartsWith("The user gave you", StringComparison.Ordinal));
        Assert.Equal(P("next"), rig.Posts.Store.Get(first)!.From.ProcessId);
    }

    /// <summary>The first agent is resumed before all of it had moved: nobody is told that the other one has everything.</summary>
    [Fact]
    public async Task AHandOverThatCouldNotBeFinished_IsNotSaidToBeDone()
    {
        var (rig, _, _) = await HalfGivenAsync();
        // The card had been put off before its button was pressed: what is said now is not.
        rig.Posts.Store.Update(Card(rig)!.Id, p => p with { SnoozedUntil = DateTime.UtcNow.AddDays(1) });

        await StartAsync(rig, "again", "--resume", Uuid);
        await rig.PassAsync();

        Assert.Equal("Not everything was given", Card(rig)!.Title);
        Assert.False(rig.Posts.Store.Cleared(Card(rig)!));
        Assert.Equal("outcome", Card(rig)!.Demand);
        Assert.Single(await ReadAllAsync(rig, "next"), m => m.StartsWith("Not all of what the user gave you", StringComparison.Ordinal));
    }

    private async Task<(Rig Rig, string Question, ServerClient Reader)> HalfGivenAsync()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        var first = await AskAsync(rig, "old", "Which region?");
        await SendAsync(rig, "old", "one");
        var reader = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(new MemoryStream()) { AutoFlush = true });
        var args = new JsonObject { ["willAck"] = true, [ProcessTokens.Param] = ProcessTokens.Issue(P("old")) };
        await rig.Messages.HandleAsync("msg.recv", reader, JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, "msg.recv", args))!, CancellationToken.None);
        await rig.EndAsync(P("old"));
        await StartInAsync(rig, "next", "/other", "--session-id", OtherUuid);
        Result(await DeclareAsync(rig, "next", first));

        await PressAsync(rig, ConversationFollow.ActGive);
        await rig.PassAsync();
        Assert.Equal(P("next"), rig.Posts.Store.Get(first)!.From.ProcessId);
        Assert.Equal("decide", Card(rig)!.Demand); // not finished
        return (rig, first, reader);
    }

    [Fact]
    public async Task AnUpdateNobodyRead_IsNoQuestion()
    {
        var (rig, first, second) = await EndedAskerAsync();
        await StartInAsync(rig, "teller", "/src", "--session-id", "11111111-2222-4333-8444-555555555555");
        var update = Result(await rig.CallAsync(rig.Posts, P("teller"), "notice.post", new { title = "Build done", scope = "host" })).GetProperty("post").GetProperty("id").GetString()!;
        await rig.EndAsync(P("teller"));

        Assert.Equal("nothing-waits", Reason(await DeclareAsync(rig, "next", update)));
        Result(await DeclareAsync(rig, "next", first));
        Result(await rig.CallAsync(rig.Posts, null, "notice.dismiss", new { ids = new[] { second } }));
        await rig.PassAsync();
        Assert.StartsWith("Give 1 open question", Card(rig)!.Title); // the card follows what waits
    }

    [Fact]
    public async Task OnlyWhatAnEndedAgentLeftCanBeAskedFor()
    {
        var (rig, first, _) = await EndedAskerAsync();
        await StartInAsync(rig, "live", "/third", "--session-id", "11111111-2222-4333-8444-555555555555");
        var live = await AskAsync(rig, "live", "Mine?");

        Assert.Equal("still-runs", Reason(await DeclareAsync(rig, "next", live)));
        Assert.Equal("yours", Reason(await DeclareAsync(rig, "live", live)));
        Assert.Equal("not-found", Reason(await DeclareAsync(rig, "next", "n-none")));
        Assert.Equal("no-identity", Reason(await rig.CallAsync(rig.Posts, null, "notice.takeOver", new { id = first })));
        Assert.Null(Card(rig));
    }

    /// <summary>A program chooses its own name: it stays a name, on one line, in the words it is put in.</summary>
    [Theory]
    [InlineData("a\nb", "a b")]
    [InlineData("  \u202Eevil\u200B ", "evil")]
    [InlineData("", "An agent")]
    public void ANameIsShownPlain(string name, string shown) => Assert.Equal(shown, ConversationFollow.Plain(name));

    [Fact]
    public void ANameIsNoMarkdown() =>
        Assert.Equal(@"\[x\]\(http\://y\) \*\*b\*\*", ConversationFollow.Escaped("[x](http://y) **b**"));
}
