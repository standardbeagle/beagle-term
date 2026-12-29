using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.ProgramQuestion;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.SessionServer.StateSummary;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary><see cref="NeedsYou"/>: what is the user's, what is an agent's, and that one wait is one entry.</summary>
public sealed class NeedsYouTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ProjectRef Web = new("origin:github.com/acme/web", "web", "git");
    private static readonly PostAsk Choice = new([new PostOption("a", "A", null), new PostOption("b", "B", null)], [], false, false);
    private static readonly PostAction Button = new("ok", "OK", "none");

    private static Post Note(string id = "n1", string kind = "update", string? title = "Done", string? from = "%1", string? category = null,
        string? demand = null, PostAsk? ask = null, IReadOnlyList<PostAction>? actions = null) =>
        new(id, category?.StartsWith("beagleterm.", StringComparison.Ordinal) == true ? Post.HostProjectKey : Web.Key, Web.Name, kind, "info", category, null,
            title, null, null, actions ?? [], new PostFrom(from, from, "claude"), Now, Now, null, null, Ask: ask, Demand: demand);

    private static NeedsYou.Terminal At(string id = "%1", string state = "working", string? agent = "claude", ActivityWhy.Why? why = null,
        PromptView? prompt = null, string? said = null, string? inferred = null, bool putAway = false) =>
        new(new LiveTerminal(id, "name " + id, agent, state, Now, null, "/w/web", why, prompt), Web,
            said is null ? null : new ActivityPublisher.TurnOutcome(Now, said), inferred is null ? null : new InferredStatus(inferred, "Asks which plan", Now, "m"), putAway);

    private static SurfaceRecord Card(string id, string owner = "%1", string carrier = "mcp", string? review = SurfaceReview.Pending, string state = "open") =>
        new(id, owner, new SurfaceEmitter(owner, owner, null), carrier, "frame", "Look at this", "beside", default, [], state, 1, Now, 0,
            review is null ? null : new SurfaceReview(review, Now, null, null));

    private static GitHubPullRequest Pr(int number, string checks = "passed", bool draft = false, string? review = null, string mergeable = "yes", string branch = "b") =>
        new(number, $"PR {number}", $"u/{number}", "ann", draft, 1, 2, branch, "abc", false, mergeable, review, [], GitHubChecks.None with { State = checks }, null, []);

    private static (string User, string Agents) Decide(IReadOnlyList<Post>? posts = null, IReadOnlyList<NeedsYou.Terminal>? terminals = null,
        IReadOnlyList<SurfaceRecord>? surfaces = null, IReadOnlyList<NeedsYou.Work>? works = null)
    {
        var (user, agents) = NeedsYou.Decide(new(posts ?? [], surfaces ?? [], terminals ?? []), works ?? []);
        static string Kinds(IEnumerable<AttentionItem> items) => string.Join(' ', items.Select(i => i.Guess ? i.Kind + "?" : i.Kind));
        return (Kinds(user), Kinds(agents));
    }

    [Fact]
    public void NothingWaiting_IsNothing()
    {
        Assert.Equal(("", ""), Decide([Note()], [At(), At("%2", "idle", said: "All done.")]));
    }

    /// <summary>What only the user can do elsewhere is theirs, once, whoever posted it.</summary>
    [Fact]
    public void AnErrand_IsTheUsers()
    {
        var errand = Note(kind: "action", demand: "blocked") with { Errand = new PostErrand("https://example.com/sign-in") };
        Assert.Equal(("decision", ""), Decide([errand], [At()]));
        Assert.Equal("https://example.com/sign-in", NeedsYou.Decide(new([errand], [], [At()]), []).NeedsYou.Single().Url);
        // Its terminal's own question is another one, also while the errand is put off.
        Assert.Equal(("decision waiting", ""), Decide([errand], [At(state: "needs-input")]));
        Assert.Equal(("waiting", ""), Decide([errand with { ReadAt = Now, SnoozedUntil = Now.AddHours(1) }], [At(state: "needs-input")]));
    }

    [Fact]
    public void ANotice_IsTheUsers_OnlyWhenItAsksThem()
    {
        Assert.Equal(("question", ""), Decide([Note(ask: Choice)]));
        // Having read a question does not answer it.
        Assert.Equal(("question", ""), Decide([Note(ask: Choice) with { ReadAt = Now }]));
        // Put away unanswered, it is not raised again, and neither is its terminal's wait for the answer.
        Assert.Equal(("", ""), Decide([Note(ask: Choice) with { ClearedAt = Now }], [At(state: "needs-input")]));
        // Snoozed is off the user's list the same way, a decision too.
        var later = Now.AddHours(1);
        Assert.Equal(("", ""), Decide([Note(ask: Choice) with { ReadAt = Now, SnoozedUntil = later }], [At(state: "needs-input")]));
        Assert.Equal(("", ""), Decide([Note(kind: "action", title: "Deploy it now?", actions: [Button]) with { ReadAt = Now, SnoozedUntil = later }]));
        // So is one asked in words, with what its terminal says in its place; a prompt on the screen is another wait.
        var words = Note(title: "Which branch?") with { ReadAt = Now, SnoozedUntil = later };
        Assert.Equal(("", ""), Decide([words], [At(state: "idle", said: "Which branch?")]));
        Assert.Equal(("permission", ""), Decide([words], [At(state: "needs-input", prompt: new PromptView("p", "Do you want to proceed?", [], []))]));
        // The user putting off a notice that asks them nothing does not take it from the agents.
        Assert.Equal(("", "notice"), Decide([Note(kind: "action", title: "The nightly crashed", actions: [Button]) with { ReadAt = Now, SnoozedUntil = later }]));
        Assert.Equal(("decision", ""), Decide([Note(kind: "action", title: "Deploy it now?", actions: [Button])]));
        Assert.Equal(("decision", ""), Decide([Note(kind: "action", title: "Deploy", actions: [Button], demand: "decide")]));
        Assert.Equal(("", "notice"), Decide([Note(kind: "action", title: "The nightly crashed", actions: [Button])]));
        // An agent cannot make its finding the user's by calling itself blocked.
        Assert.Equal(("", "notice"), Decide([Note(kind: "action", title: "The nightly crashed", actions: [Button], demand: "blocked")]));
        Assert.Equal(("", ""), Decide([Note(kind: "action", title: "Deployed", actions: [Button], demand: "outcome")]));
    }

    [Fact]
    public void ANotice_WithoutButtons_IsJudgedByWhatItSays()
    {
        Assert.Equal(("", "notice"), Decide([Note(kind: "action", title: "The nightly crashed")]));
        Assert.Equal(("", ""), Decide([Note(kind: "action", title: "Deployed", demand: "outcome")]));
        Assert.Equal(("question", ""), Decide([Note(kind: "action", title: "Which plan?")]));
        Assert.Equal(("question", ""), Decide([Note(title: "Shall I merge #12?")]));
        Assert.Equal(("question", ""), Decide([Note(title: "The plan", demand: "decide")]));
        // Seen is not answered; put away is.
        foreach (var asked in new[] { Note(title: "Shall I merge #12?"), Note(title: "The plan", demand: "decide") })
        {
            Assert.Equal(("question", ""), Decide([asked with { ReadAt = Now }]));
            Assert.Equal(("", ""), Decide([asked with { ReadAt = Now, ClearedAt = Now }]));
            Assert.Equal(("", ""), Decide([asked with { ReadAt = Now, Resolved = new PostResolved(InboxRule.Answered, Now) }]));
        }
        Assert.Equal(("", "notice"), Decide([Note(title: "No disk left", demand: "blocked")]));
        Assert.Equal(("decision", ""), Decide([Note(kind: "action", title: "Built", actions: [Button]) with { Body = "All green.\nShip it now?\n" }]));
        Assert.Equal(("", ""), Decide([Note(kind: "action", title: "Which plan?") with { Answer = new PostAnswer(null, [], "the first", null, "window", Now) }]));
    }

    [Fact]
    public void WhatTheDaemonReallyPosts_IsPutWhereItBelongs()
    {
        var store = new PostStore(null);
        var notices = new HostNotices(store, new FakeTimeProvider(new DateTimeOffset(Now)), "box");
        notices.PromptWaiting(new string('a', 32), "Password");
        notices.Addon("web", "web cannot run", "Its command is missing.");
        notices.Addon("web", "web was added", "By an agent.", HostNotices.AddonAdded);
        notices.Busy("process.output");
        Assert.Equal(4, store.List().Count);
        // Reading that something waits, or does not work, does not end it.
        foreach (var posts in new[] { store.List(), [.. store.List().Select(p => p with { ReadAt = Now })] })
            Assert.Equal(["outage", "permission"], Decide(posts).User.Split(' ').Order());

        // Nor is it off the user's lists by being read, until they put it away: a window goes by that.
        store.MarkRead(null, Post.HostProjectKey);
        Assert.Equal(["outage", "permission"], Decide([.. store.List().Where(p => !store.Cleared(p))]).User.Split(' ').Order());
        store.MarkRead(null, Post.HostProjectKey, clear: true);
        Assert.DoesNotContain(store.List(), p => !store.Cleared(p));
        Assert.Equal(("", ""), Decide(store.List()));
    }

    [Fact]
    public void ANotice_ThatIsOver_WaitsForNobody()
    {
        foreach (var n in new[] { Note(ask: Choice), Note(kind: "action", title: "x", actions: [Button]) })
        {
            Assert.Equal(("", ""), Decide([n with { DismissedAt = Now }]));
            Assert.Equal(("", ""), Decide([n with { Resolved = new PostResolved("done", Now) }]));
            Assert.Equal(("", ""), Decide([n with { State = Post.Withdrawn }]));
        }
    }

    [Fact]
    public void BeagleTermsOwnNotices_SayWhatTheyAre()
    {
        Assert.Equal(("outage", ""), Decide([Note(category: "beagleterm.host", demand: "blocked", from: null)]));
        Assert.Equal(("decision", ""), Decide([Note(category: "beagleterm.account", demand: "decide", from: null)]));
        Assert.Equal(("decision", ""), Decide([Note(kind: "action", category: "beagleterm.config", actions: [Button], from: null)]));
        Assert.Equal(("", ""), Decide([Note(category: "beagleterm.host", demand: "outcome", from: null)]));
        Assert.Null(NeedsYou.Decide(new([Note(category: "beagleterm.host", demand: "blocked", from: null)], [], []), []).NeedsYou[0].Key);
    }

    [Fact]
    public void ACard_ItsNotice_AndItsTerminal_AreOneWait()
    {
        var waiting = At(state: "needs-input");
        Assert.Equal(("decision", ""), Decide(surfaces: [Card("s1")], terminals: [waiting]));
        Assert.Equal(("question", ""), Decide([Note(ask: Choice) with { Thread = "s1" }], [waiting], [Card("s1")]));
        // Put away in the inbox is put away: the card behind it does not bring it back.
        Assert.Equal(("", ""), Decide([Note(ask: Choice) with { Thread = "s1", DismissedAt = Now }], [At()], [Card("s1")]));
        // Another terminal's waiting is its own.
        Assert.Equal(("decision waiting", ""), Decide(surfaces: [Card("s1")], terminals: [At(), At("%2", "needs-input")]));
    }

    [Fact]
    public void ACard_WaitsOnlyWhileItsReviewIsPending()
    {
        Assert.Equal(("", ""), Decide(surfaces: [Card("s1", review: null), Card("s2", review: SurfaceReview.Submitted)]));
    }

    [Fact]
    public void AConsent_IsADecision_AndDoesNotHideWhatItsTerminalAsks()
    {
        var consent = Card(UserConsent.IdPrefix + "1", carrier: UserConsent.Carrier, review: null);
        Assert.Equal(("decision waiting", ""), Decide(surfaces: [consent], terminals: [At(state: "needs-input")]));
        // Only the daemon asks for consent.
        Assert.Equal(("", ""), Decide(surfaces: [consent with { Carrier = "mcp" }]));
    }

    [Fact]
    public void ATerminal_SaysWhatItWaitsFor()
    {
        var prompt = new PromptView("p", "Run rm?", [], []);
        Assert.Equal(("permission", ""), Decide(terminals: [At(state: "needs-input", prompt: prompt)]));
        // A program's question about its own setup asks for no permission, and is not worded as one.
        Assert.Equal(("waiting", ""), Decide(terminals: [At(state: "needs-input", prompt: prompt with { IsSetup = true })]));
        Assert.Equal(("question waiting", ""), Decide([Note(ask: Choice)], [At(state: "needs-input", prompt: prompt with { IsSetup = true })]));
        // Answering the card does not answer the prompt.
        Assert.Equal(("question permission", ""), Decide([Note(ask: Choice)], [At(state: "needs-input", prompt: prompt)]));
        Assert.Equal(("question", ""), Decide(terminals: [At(state: "idle", said: "Shall I merge it?")]));
        Assert.Equal(("waiting?", ""), Decide(terminals: [At(inferred: InferredStatus.NeedsInput)]));
        Assert.Equal(("", ""), Decide(terminals: [At(inferred: InferredStatus.NeedsInput, putAway: true)]));
        Assert.Equal(("", ""), Decide(terminals: [At(state: "idle", said: "Shall I merge it?", putAway: true)]));
        Assert.Equal(("", ""), Decide([Note(ask: Choice) with { DismissedAt = Now }], [At(inferred: InferredStatus.Working)]));
    }

    [Fact]
    public void ANotice_TheUserPutAway_WaitsNoLonger_NorDoesItsTerminalInItsPlace()
    {
        foreach (var n in new[] { Note(ask: Choice), Note(kind: "action", title: "Deploy it now?", actions: [Button]), Note(kind: "action", title: "The nightly crashed") })
            Assert.Equal(("", ""), Decide([n with { ReadAt = Now, ClearedAt = Now }]));
        Assert.Equal(("", ""), Decide([Note(ask: Choice) with { ReadAt = Now, ClearedAt = Now }], [At(state: "needs-input")]));
        // What the terminal comes to ask later is another wait; what it waited for already is not.
        var earlier = Note(ask: Choice) with { ReadAt = Now, ClearedAt = Now.AddMinutes(-5) };
        Assert.Equal(("question", ""), Decide([earlier], [At(state: "idle", said: "Shall I merge it?")]));
        Assert.Equal(("", ""), Decide([earlier with { ClearedAt = Now }], [At(state: "idle", said: "Shall I merge it?")]));
        var since = new ActivityWhy.Why(ActivityWhy.NeedsYou, "Waiting on you", "Which branch?", null, Now, null);
        Assert.Equal(("waiting", ""), Decide([earlier], [At(state: "needs-input", why: since)]));
        // A guess read off the screen later may be of the same question, which still stands there.
        Assert.Equal(("", ""), Decide([earlier], [At(inferred: InferredStatus.NeedsInput)]));
        // A prompt on its screen is another wait.
        var prompt = new PromptView("p", "Do you want to proceed?", [], []);
        Assert.Equal(("permission", ""), Decide([Note(ask: Choice) with { ReadAt = Now, ClearedAt = Now }], [At(state: "needs-input", prompt: prompt)]));
    }

    [Fact]
    public void AQuietAgent_IsAnAgentsJob_UnlessItAsked()
    {
        var stuck = new ActivityWhy.Why(ActivityWhy.Stuck, "Said nothing for 11 h", null, null, Now, null);
        Assert.Equal(("", "quiet"), Decide(terminals: [At(why: stuck)]));
        Assert.Equal(("waiting?", ""), Decide(terminals: [At(why: stuck, inferred: InferredStatus.NeedsInput)]));
        Assert.Equal(("question", ""), Decide([Note(ask: Choice)], [At(why: stuck)]));
        Assert.Equal(("", ""), Decide(terminals: [At(why: stuck, agent: null)]));
    }

    [Fact]
    public void APullRequest_IsNeverTheUsers_AndNamesTheAgentOnIt()
    {
        var github = new GitHubWork(GitHubWorkStates.Ok, ReadAt: 7, DefaultBranch: "main")
        {
            PullRequests = [Pr(1), Pr(2, "failed", branch: "fix/login"), Pr(3, review: "changes-requested"), Pr(4, mergeable: "conflicts"),
                Pr(5, "running"), Pr(6, "failed", draft: true), Pr(7, "none")],
        };
        PlacedTerminal On(string id, string? agent, DateTime since) => new(new LiveTerminal(id, "name " + id, agent, "working", since, null, "/w/web"),
            new RepoIdentity(RepoIdentityStates.Repo, "/w/web", "/w/web", "fix/login", false, "github.com/acme/web"));
        var pieces = WorkPieces.Build(github, new TrackedTasks("ok"), [On("%9", null, Now.AddHours(-3)), On("%2", "claude", Now), On("%1", "codex", Now.AddHours(-1))], []);
        var (user, agents) = NeedsYou.Decide(new([], [], []), [new(Web.Key, Web.Name, github, pieces)]);
        Assert.Empty(user);
        Assert.Equal(["1 not-merged -", "2 checks-failed %1", "3 changes-requested -", "4 conflicts -"],
            agents.OrderBy(i => i.Number).Select(i => $"{i.Number} {i.Kind} {i.Owner?.ProcessId ?? "-"}"));
        Assert.All(agents, i => Assert.Equal(7, i.ReadAt));
    }

    [Fact]
    public void WhatWaitedLongest_IsFirst_AndLongTitlesAreCut()
    {
        var old = Note("old", ask: Choice, title: new string('x', 298) + "😀tail") with { CreatedAt = Now.AddHours(-2) };
        var (user, _) = NeedsYou.Decide(new([Note("new", ask: Choice), old], [], []), []);
        Assert.Equal(["old", "new"], user.Select(i => i.NoticeId));
        Assert.True(user[0].Title.Length <= NeedsYou.MaxTitleChars);
        Assert.EndsWith("x…", user[0].Title);
    }

    [Fact]
    public void APlansQuestions_AreOneWait_TheirRound_WithItsItem()
    {
        RoundQuestion Asks(string id, string text) => new(id, QuestionRound.Text, text, [], [], true, true, 0, 1, true, null, null);
        var round = Note("n0", kind: "action", title: "2 questions about planned work", from: null) with
        {
            CreatedAt = Now.AddHours(-1), Work = new PostWork("b1"),
            Round = new PostRound(PostRound.QuestionKind, "plan:b1:1", PostRound.BindItem, Questions: [Asks("q1", "Keep the old one?"), Asks("q2", "For how long?")]),
        };
        var ofAgent = Note(ask: Choice) with { Work = new PostWork("b2") };
        var (user, agents) = NeedsYou.Decide(new([ofAgent, round], [], []), []);
        Assert.Empty(agents);
        // An agent's own question names its terminal, not the item that runs in it.
        Assert.Equal([(AttentionKinds.Question, "n0", "b1"), (AttentionKinds.Question, "n1", null)], user.Select(i => (i.Kind, i.NoticeId, i.ItemId)));
        Assert.Equal((Web.Key, Web.Name, new DateTimeOffset(Now.AddHours(-1)).ToUnixTimeMilliseconds()), (user[0].Key, user[0].Project, user[0].Since));
        Assert.Empty(NeedsYou.Decide(new([round with { ReadAt = Now, ClearedAt = Now }], [], []), []).NeedsYou);
    }

    [Fact]
    public async Task TheMethod_AnswersForTheHost_AndForOneProject()
    {
        const string origin = "github.com/acme/web";
        var gh = new GitHubReposTests.Gh();
        var time = new FakeTimeProvider(new DateTimeOffset(Now));
        var web = new ProjectEntry(Web.Key, "git", "web", origin, "/w/web", null, [], default, default, false);
        var local = web with { Key = "repo:/x", Name = "local", OriginUrl = null };
        var everywhere = new[]
        {
            (new LiveTerminal("%1", "claude", "claude", "needs-input", Now, null, "/w/web"), (ProjectRef?)Web,
                new RepoIdentity(RepoIdentityStates.Repo, "/w/web", "/w/web", "fix/login")),
            (new LiveTerminal("%2", "codex", "codex", "needs-input", Now, null, "/w/notes"), null, RepoIdentity.NoRepo),
        };
        var handler = new ProjectWorkRpcHandler(new HostWork(gh, time, new WorktrackTasksTests.Worktrack { Installed = false })
        {
            Projects = () => [web, local],
            Everywhere = _ => Task.FromResult<IReadOnlyList<(LiveTerminal, ProjectRef?, RepoIdentity)>>(everywhere),
            Asking = all => new([], [], [.. all.Select(t => new NeedsYou.Terminal(t.Terminal, t.Project))]),
        })
        {
            Find = r => r == "web" ? (web, []) : r == "local" ? (local, []) : (null, []),
        };
        var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        async Task<JsonElement> Call(object args)
        {
            var start = output.Length;
            await handler.HandleAsync("project.attention", client, new JsonRpcRequest(1, "project.attention", JsonSerializer.SerializeToElement(args)), CancellationToken.None)
                .WaitAsync(TestTimeouts.Hang);
            return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray(), (int)start, (int)(output.Length - start))).RootElement.Clone();
        }

        // The whole host never reads GitHub; it says what it does not know.
        var host = (await Call(new { })).GetProperty("result");
        Assert.Equal(0, gh.Reads);
        Assert.Equal((2, 0, 1), (host.GetProperty("needsYouTotal").GetInt32(), host.GetProperty("forAgentsTotal").GetInt32(), host.GetProperty("projectsNotRead").GetInt32()));
        Assert.False(host.GetProperty("needsYou")[1].TryGetProperty("project", out _));

        var one = (await Call(new { project = "web" })).GetProperty("result");
        Assert.Equal(1, gh.Reads);
        Assert.Equal((1, 0), (one.GetProperty("needsYouTotal").GetInt32(), one.GetProperty("projectsNotRead").GetInt32()));
        Assert.Equal("%1", one.GetProperty("needsYou")[0].GetProperty("owner").GetProperty("processId").GetString());

        // What one question read, the next answer for the host holds. A project that is not on GitHub is not "not read".
        host = (await Call(new { })).GetProperty("result");
        Assert.Equal((1, 0), (gh.Reads, host.GetProperty("projectsNotRead").GetInt32()));
        Assert.Equal(0, (await Call(new { project = "local" })).GetProperty("result").GetProperty("needsYouTotal").GetInt32());

        Assert.Equal("not-found", (await Call(new { project = "x" })).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Equal("bad-request", (await Call(new { project = 3 })).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }
}
