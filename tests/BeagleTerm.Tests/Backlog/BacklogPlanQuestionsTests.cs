using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.ProgramQuestion;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>A plan's questions as one round among the posts: asked once, answered once, and never lost between the two files.</summary>
public sealed class BacklogPlanQuestionsTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("plan-questions");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero));

    public void Dispose() => _temp.Dispose();

    /// <summary>One daemon on the two files; another one on them is the same host after a restart.</summary>
    private sealed record Daemon(BacklogService Service, PostRpcHandler Posts, BacklogPlanQuestions Questions)
    {
        public IReadOnlyList<Post> Rounds => Posts.Store.List(filter: p => p.Work is not null);
        public Post Open => Assert.Single(Rounds, p => p.State == Post.Open);
        public BacklogItem Item(string id) => Service.Store.Get(id)!;
    }

    private Daemon Start(bool follows = true)
    {
        var projects = new ProjectRegistry(null, _time, home: Path.Combine(_temp.Path, "home"));
        var backlog = new BacklogStore(Path.Combine(_temp.Path, "backlog.db"));
        var posts = new PostStore(Path.Combine(_temp.Path, "posts.db"), _time);
        var service = new BacklogService(backlog, _time, 2, plansFirst: true) { NudgeOnChange = false };
        var handler = new PostRpcHandler(posts, new ProjectRpcHandler(projects));
        var questions = new BacklogPlanQuestions(service, posts);
        handler.AnswerItemRound = questions.Answer;
        _ = new BacklogRpcHandler(service, projects) { Questions = follows ? questions : null };
        return new Daemon(service, handler, questions);
    }

    private string Asking(Daemon d, params string[] questions) => Asking(d, null, questions);

    private string Asking(Daemon d, PlanChoices? choices, params string[] questions)
    {
        var id = d.Service.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, "Build the thing", null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        Give(d, id, 0, choices, questions);
        return id;
    }

    private void Give(Daemon d, string id, int revision, PlanChoices? choices, params string[] questions) =>
        Assert.Equal(BacklogService.Outcome.Done, d.Service.SetPlan(id, new WorkPlan
        {
            Revision = 0, Summary = "s", Touches = ["src/" + id], Questions = questions, Choices = choices is null ? null : [choices],
            CheckedCommit = new string('a', 40), CheckedAt = _time.GetUtcNow().UtcDateTime, WrittenBy = "agent", WrittenAt = _time.GetUtcNow().UtcDateTime,
        }, revision).Outcome);

    private static async Task<string?> CallAsync(Daemon d, string method, object args, bool window = true)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        if (window) Assert.True(client.TryDeclareWindow());
        await d.Posts.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!, CancellationToken.None);
        var reply = Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement)
            .First(f => f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number);
        return !reply.TryGetProperty("error", out var e) ? null : e.TryGetProperty("data", out var data) && data.TryGetProperty("reason", out var r) ? r.GetString() : "refused";
    }

    private static Task<string?> AnswerAsync(Daemon d, Post round, string? text, string[]? choices = null, bool window = true) => CallAsync(d, "post.answer",
        new { id = round.Id, answers = round.Round!.Questions!.ToDictionary(q => q.Id, _ => new { choices = choices ?? [], text }) }, window);

    [Fact]
    public async Task A_plans_questions_are_one_round_and_the_answer_reaches_the_item()
    {
        var d = Start();
        var id = Asking(d, new PlanChoices("Which store?", [new("SQLite", "One file"), new("Postgres")], "SQLite", "It is there already"), "Which store?", "What name?");
        var round = d.Open;
        Assert.Equal((id, PostRound.BindItem, "app"), (round.Work!.ItemId, round.Round!.Bind, round.ProjectKey));
        var (first, second) = (round.Round.Questions![0], round.Round.Questions[1]);
        Assert.Equal((QuestionRound.Choice, "It is there already", true), (first.Kind, first.Why, first.FreeText));
        Assert.Equal([first.Options[0].Id], first.Recommended);
        Assert.Equal((QuestionRound.Text, "What name?"), (second.Kind, second.Prompt));

        // One wait on the user's list, which is the round itself.
        Assert.True(d.Posts.Store.NeedsYou(round));
        var needs = NeedsYou.Of(round);
        Assert.Equal(BeagleTerm.Capabilities.AttentionKinds.Question, needs);

        // Half an answer is none.
        Assert.NotNull(await CallAsync(d, "post.answer", new { id = round.Id, answers = new Dictionary<string, object> { [first.Id] = new { choices = new[] { first.Options[1].Id } } } }));
        Assert.False(d.Item(id).PlanAnswered);
        Assert.Null(await CallAsync(d, "post.answer", new
        {
            id = round.Id,
            answers = new Dictionary<string, object> { [first.Id] = new { choices = new[] { first.Options[1].Id }, text = "the big one" }, [second.Id] = new { choices = Array.Empty<string>(), text = "Rex" } },
        }));
        var item = d.Item(id);
        Assert.True(item is { PlanAnswered: true, PlanAskedAt: not null });
        Assert.Equal(["Postgres\nthe big one", "Rex"], item.PlanAnswers!.Select(a => a.Answer));
        Assert.Equal(Post.Answered, Assert.Single(d.Rounds).State);
        Assert.Contains(first.Options[1].Id, Assert.Single(d.Rounds).Answer!.Values!.Value.GetRawText());

        // Answered once: a second window is told, and nothing of it counts.
        Assert.NotNull(await AnswerAsync(d, round, "late"));
        Assert.Equal(2, d.Item(id).PlanAnswers!.Count);
    }

    [Fact]
    public async Task Only_a_window_answers_and_an_agent_cannot_take_it_away()
    {
        var d = Start();
        var id = Asking(d, "Which?");
        Assert.NotNull(await AnswerAsync(d, d.Open, "mine", window: false));
        await CallAsync(d, "post.withdraw", new { id = d.Open.Id }, window: false);
        await CallAsync(d, "post.dismiss", new { ids = new[] { d.Open.Id } }, window: false);
        Assert.Equal(Post.Open, d.Open.State);
        Assert.False(d.Item(id).PlanAnswered);
    }

    [Fact]
    public async Task Closing_it_is_not_an_answer_and_the_item_still_asks()
    {
        var d = Start();
        var id = Asking(d, "Which?");
        Assert.Null(await CallAsync(d, "post.dismiss", new { ids = new[] { d.Open.Id } }));
        d.Questions.SyncAll();
        var round = d.Open;
        Assert.True(d.Posts.Store.Cleared(round));
        Assert.True(d.Service.AsksUser(d.Item(id)));
        Assert.Null(await AnswerAsync(d, round, "this"));
        Assert.True(d.Item(id).PlanAnswered);
    }

    [Theory]
    [InlineData("hold")]
    [InlineData("remove")]
    [InlineData("new plan")]
    [InlineData("edit")]
    [InlineData("landed")]
    public async Task What_ends_the_question_withdraws_its_round_and_a_late_answer_is_refused(string by)
    {
        var d = Start();
        var id = Asking(d, "Which?");
        var old = d.Open;
        switch (by)
        {
            case "hold": d.Service.SetHeld(id, true); break;
            case "remove": Assert.Equal(BacklogService.Outcome.Done, d.Service.Remove(id)); break;
            case "new plan": Give(d, id, 1, null, "Which then?"); break;
            case "edit": d.Service.Store.Put(d.Item(id) with { Plan = null, PlanAnswers = null, PlanRevision = 2 }); break;
            case "landed": d.Service.Store.Put(d.Item(id) with { State = BacklogStates.Finished, EndedAt = _time.GetUtcNow().UtcDateTime }); break;
        }
        // The last two are changed past the service here: the next look finds them.
        d.Questions.SyncAll();
        Assert.Equal(Post.Withdrawn, d.Posts.Store.Get(old.Id)!.State);
        Assert.Equal("withdrawn", await AnswerAsync(d, old, "late"));
        Assert.True(d.Service.Store.Get(id)?.PlanAnswers is null or { Count: 0 });
        if (by == "new plan") Assert.Equal("Which then?", d.Open.Title);
        if (by == "hold")
        {
            // Let go on, it asks again in the same place.
            d.Service.SetHeld(id, false);
            Assert.Equal(old.Id, d.Open.Id);
        }
    }

    [Fact]
    public async Task An_answer_that_overtakes_the_withdrawal_is_refused_too()
    {
        var d = Start(follows: false);
        var id = Asking(d, "Which?");
        d.Questions.SyncAll();
        var old = d.Open;
        Give(d, id, 1, null, "Which then?");
        Assert.Equal(PostRpcHandler.Superseded, await AnswerAsync(d, old, "late"));
        Assert.Equal((Post.Withdrawn, "Which then?"), (d.Posts.Store.Get(old.Id)!.State, d.Open.Title));
        Assert.False(d.Item(id).PlanAnswered);
    }

    [Fact]
    public void A_restart_asks_nothing_twice()
    {
        var first = Start();
        var id = Asking(first, "Which?");
        var asked = first.Open.Id;
        first.Service.Store.Flush();
        var second = Start();
        second.Questions.SyncAll();
        second.Questions.SyncAll();
        Assert.Equal(asked, Assert.Single(second.Rounds).Id);
        Assert.True(second.Service.AsksUser(second.Item(id)));
    }

    [Fact]
    public void A_crash_before_the_round_was_written_asks_after_the_restart()
    {
        var first = Start(follows: false);
        var id = Asking(first, "Which?");
        Assert.Empty(first.Rounds);
        var second = Start();
        second.Questions.SyncAll();
        Assert.Equal(id, second.Open.Work!.ItemId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_crash_between_the_items_answer_and_the_rounds_record_keeps_the_answer(bool plannedAgain)
    {
        var first = Start(follows: false);
        var id = Asking(first, "Which?");
        first.Questions.SyncAll();
        var round = first.Open.Id;
        first.Service.AnswerPlan(id, 1, [new PlanReply("Which?", "this")]);
        if (plannedAgain) Give(first, id, 2, null);
        var second = Start();
        second.Questions.SyncAll();
        var post = second.Posts.Store.Get(round)!;
        Assert.Equal(Post.Answered, post.State);
        Assert.Contains("this", post.Answer!.Values!.Value.GetRawText());
        Assert.Single(second.Rounds);
    }

    [Fact]
    public void An_answer_the_round_has_and_the_item_lost_is_given_to_the_item()
    {
        var d = Start(follows: false);
        var id = Asking(d, "Which?");
        d.Questions.SyncAll();
        var values = QuestionRound.AnswerWire(new Dictionary<string, QuestionAnswer> { ["q1"] = new([], "this") });
        d.Posts.Store.RecordAnswer(d.Open.Id, new PostAnswer("answer", [], null, values, "protocol", _time.GetUtcNow().UtcDateTime));
        d.Questions.SyncAll();
        Assert.Equal("this", Assert.Single(d.Item(id).PlanAnswers!).Answer);
        Assert.Equal(Post.Answered, Assert.Single(d.Rounds).State);
    }

    [Fact]
    public async Task What_an_older_build_asked_and_was_answered_is_carried_over()
    {
        // It wrote no choices and no round, and let half of a plan's questions be answered.
        var old = Start(follows: false);
        var (open, half, done) = (Asking(old, "Which?"), Asking(old, "First?", "Second?"), Asking(old, "Done?"));
        old.Service.AnswerPlan(half, 1, [new PlanReply("First?", "one")]);
        old.Service.AnswerPlan(done, 1, [new PlanReply("Done?", "yes")]);
        // Asked again for a plan that nobody here writes.
        old.Service.Store.Put(old.Item(half) with { PlanAskedAt = null });
        var now = Start();
        now.Questions.SyncAll();
        Assert.Equal(new[] { open, half }.Order(), now.Rounds.Select(p => p.Work!.ItemId).Order());
        var rest = now.Rounds.Single(p => p.Work!.ItemId == half);
        Assert.Equal("Second?", rest.Title);
        Assert.Null(await AnswerAsync(now, rest, "two"));
        Assert.Equal(["one", "two"], now.Item(half).PlanAnswers!.Select(a => a.Answer));
        Assert.True(now.Item(half).PlanAnswered && now.Item(done).PlanAnswered);
    }

    [Fact]
    public async Task While_a_live_upgrade_is_under_way_nothing_is_asked_answered_or_taken_back()
    {
        var d = Start();
        var id = Asking(d, "Which?");
        var round = d.Open;
        Assert.True(await d.Service.FreezeAsync(TestTimeouts.Hang));
        Assert.Equal(PostRpcHandler.NotSaved, await AnswerAsync(d, round, "this"));
        d.Service.Store.Put(d.Item(id) with { HeldAt = _time.GetUtcNow().UtcDateTime });
        d.Questions.SyncAll();
        Assert.Equal(Post.Open, d.Open.State);
        d.Service.ResumeAfterHandover();
        d.Questions.SyncAll();
        Assert.Equal(Post.Withdrawn, d.Posts.Store.Get(round.Id)!.State);
    }
}
