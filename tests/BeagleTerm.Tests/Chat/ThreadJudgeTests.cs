using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.StateSummary;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>What is asked, what is never asked, and which answers count (docs/design/chat-threads.md §3).</summary>
public sealed class ThreadJudgeTests
{
    private static readonly ChatRecent Talk = ChatRecent.None.WithMessage("fix the login form").WithAnswer("The form is fixed.");

    private sealed class Model(Func<string, Task<string?>> answer) : IStateModel
    {
        public int Asked;
        public string? Prompt;
        string IStateModel.Model => "fake";
        public Task<string?> AskAsync(string system, string prompt, CancellationToken ct)
        {
            Asked++;
            Prompt = prompt;
            return answer(prompt);
        }
    }

    [Theory]
    [InlineData("yes please do all of that now")]
    [InlineData("Actually use the other button colour there")]
    [InlineData("run the tests again")]
    [InlineData("/compact keep only the login work")]
    public void AnswersCorrectionsAndCommands_Stay(string text) => Assert.True(ThreadJudge.Stays(text, Talk));

    [Fact]
    public void SeparateWorkIsAsked_ButNotAfterAQuestion_NorInAChatNobodyHeard()
    {
        const string text = "write a changelog for the last release";
        Assert.False(ThreadJudge.Stays(text, Talk));
        Assert.True(ThreadJudge.Stays(text, Talk.WithAnswer("Which file should I start with?")));
        Assert.True(ThreadJudge.Stays(text, ChatRecent.None.WithAnswer("Hello.")));
    }

    [Theory]
    [InlineData("""{"to":"new","title":"Release  changelog\n"}""", "new", "Release changelog")]
    [InlineData("""Sure: {"to":"here"}""", "here", null)]
    [InlineData("""{"to":"unsure","title":"x"}""", "unsure", null)]
    [InlineData("""{"to":"new"}""", "unsure", null)]
    public void AnAnswerIsRead(string answer, string to, string? title) =>
        Assert.Equal(new ThreadJudgement(to, title), ThreadJudge.Read(answer));

    [Theory]
    [InlineData(null)]
    [InlineData("new")]
    [InlineData("""{"to":"elsewhere"}""")]
    [InlineData("""{"to":""")]
    public void AnythingElseIsNoAnswer(string? answer) => Assert.Null(ThreadJudge.Read(answer));

    [Fact]
    public void ItSeesFourMessagesAndTheEndOfTheAnswer_Cut()
    {
        var recent = Enumerable.Range(1, 6).Aggregate(ChatRecent.None, (r, i) => r.WithMessage($"m{i} " + new string('x', 300)))
            .WithAnswer("start" + new string('y', 500));
        Assert.Equal(["m3", "m4", "m5", "m6"], recent.Messages.Select(m => m[..2]));
        Assert.All(recent.Messages, m => Assert.Equal(ChatRecent.MaxMessageChars, m.Length));
        Assert.Equal(new string('y', ChatRecent.MaxAnswerChars), recent.Answer);
    }

    [Fact]
    public async Task ThreeFailuresInARow_AndItRestsTenMinutes()
    {
        var time = new FakeTimeProvider();
        var works = false;
        var model = new Model(_ => works ? Task.FromResult<string?>("""{"to":"here"}""") : throw new IOException("no"));
        var judge = new ThreadJudge(model, time);
        for (var i = 0; i < 3; i++) Assert.Null(await judge.AskAsync("t", Talk, default));
        Assert.False(judge.Available);
        Assert.Null(await judge.AskAsync("t", Talk, default));
        Assert.Equal(3, model.Asked);

        time.Advance(ThreadJudge.Rest);
        works = true;
        Assert.Equal("here", (await judge.AskAsync("t", Talk, default))?.To);
    }

    [Fact]
    public async Task AModelThatNeverAnswers_IsLeftAfterTenSeconds()
    {
        var time = new FakeTimeProvider();
        var judge = new ThreadJudge(new Model(_ => new TaskCompletionSource<string?>().Task), time);
        var asked = judge.AskAsync("t", Talk, default);
        time.Advance(ThreadJudge.CallTimeout);
        Assert.Null(await asked.WaitAsync(Helpers.TestTimeouts.Hang));
    }

    [Fact]
    public void Off_FindsNoModel()
    {
        var detected = false;
        Assert.Null(ThreadJudge.Create(name => name == ThreadJudge.EnvVar ? "off" : null, () => { detected = true; return (null, ""); }));
        Assert.False(detected);
    }

    /// <summary>Where the chats run another CLI, a question never goes to the user's own.</summary>
    [Fact]
    public async Task TheCliOfTheChatsAnswers()
    {
        using var dir = TestTempDir.Create("thread-judge");
        var script = Path.Combine(dir.Path, "answers");
        await File.WriteAllTextAsync(script, "");
        var asked = new List<string>();
        var (model, _) = ClaudeCliStateModel.Detect("m", resolve: c => { asked.Add(c); return script; },
            cli: AiCliOverride.Resolve("claude", null, _ => "node /mock/claude.js"));
        Assert.NotNull(model);
        Assert.Equal(["node"], asked);
        Assert.Equal(["/mock/claude.js"], ((ClaudeCliStateModel)model).Leading);
    }

    [Fact]
    public void Counts_SurviveARestart_AndABrokenFile()
    {
        using var dir = TestTempDir.Create("thread-judge");
        var path = Path.Combine(dir.Path, ThreadJudgeCounts.FileName);
        new ThreadJudgeCounts(path).Add(ThreadJudgeCounts.Marked);
        new ThreadJudgeCounts(path).Add(ThreadJudgeCounts.Marked);
        Assert.Equal(2, new ThreadJudgeCounts(path)[ThreadJudgeCounts.Marked]);
        File.WriteAllText(path, "{");
        Assert.Equal(0, new ThreadJudgeCounts(path)[ThreadJudgeCounts.Marked]);
    }
}
