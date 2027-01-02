using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>What clients see and change of Entered and Ready to run. The rule itself is <see cref="BacklogReadyServiceTests"/>'s.</summary>
public sealed class BacklogReadyRpcTests : IDisposable
{
    private const string Commit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private readonly TestTempDir _temp = TestTempDir.Create("backlog-ready-rpc");
    private readonly BacklogService _service;
    private readonly BacklogRpcHandler _handler;
    private readonly PostRpcHandler _posts;

    public BacklogReadyRpcTests()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero));
        var projects = new ProjectRegistry(null, time, home: Path.Combine(_temp.Path, "home"));
        projects.Record("/w/app", new RepoIdentity(RepoIdentityStates.Repo, "/w/app", "/w/app", "main", false, "github.com/acme/app"), opened: false);
        _service = new BacklogService(new BacklogStore(null), time, maxRunning: 2, plansFirst: true) { NudgeOnChange = false };
        _posts = new PostRpcHandler(new PostStore(null, time), new ProjectRpcHandler(projects));
        var questions = new BacklogPlanQuestions(_service, _posts.Store);
        _posts.AnswerItemRound = questions.Answer;
        _handler = new BacklogRpcHandler(_service, projects) { Questions = questions };
    }

    /// <summary>The user, or whoever says so, answers the one question an item's plan asks.</summary>
    private Task<JsonElement> AnswerAsync(string id, string text, bool window = true)
    {
        var round = Assert.Single(_posts.Store.List(filter: p => p.Work?.ItemId == id && p.State == Post.Open));
        return CallAsync("post.answer", new { id = round.Id, answers = new Dictionary<string, object> { [round.Round!.Questions![0].Id] = new { choices = Array.Empty<string>(), text } } }, window);
    }

    public void Dispose() => _temp.Dispose();

    private async Task<JsonElement> CallAsync(string method, object args, bool window = false)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        if (window) Assert.True(client.TryDeclareWindow());
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!;
        await (method.StartsWith("post.", StringComparison.Ordinal) ? _posts.HandleAsync(method, client, request, CancellationToken.None) : _handler.HandleAsync(method, client, request, CancellationToken.None));
        return Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .First(f => f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number);
    }

    private static string? Reason(JsonElement reply) => reply.TryGetProperty("error", out var e) ? e.GetProperty("data").GetProperty("reason").GetString() : null;
    private static JsonElement Item(JsonElement reply) => reply.GetProperty("result").GetProperty("item");
    private JsonElement Planning(string id) => JsonSerializer.SerializeToElement(_handler.Wire(_service.Store.Get(id)!)).GetProperty("planning");
    private static object Plan(params string[] touches) => new { commit = Commit, summary = "do it", touches, testedBy = "tman testf X", questions = Array.Empty<string>() };

    [Fact]
    public async Task A_base_branch_is_kept_with_the_item_or_its_project_and_checked()
    {
        var id = Item(await CallAsync("backlog.add", new { project = "app", prompt = "First", baseBranch = "release/2" })).GetProperty("id").GetString()!;
        Assert.Equal("release/2", _service.Store.Get(id)!.BaseBranch);
        foreach (var bad in new object[] { "-x", "a..b", "a b", new string('a', 201), 5 })
        {
            Assert.Equal("bad-branch", Reason(await CallAsync("backlog.add", new { project = "app", prompt = "x", baseBranch = bad })));
            Assert.Equal("bad-branch", Reason(await CallAsync("backlog.planSettings", new { project = "app", baseBranch = bad })));
        }

        async Task<string?> SetAsync(object args) => (await CallAsync("backlog.planSettings", args)).GetProperty("result").TryGetProperty("baseBranch", out var b) ? b.GetString() : null;
        Assert.Equal("develop", await SetAsync(new { project = "app", baseBranch = "develop" }));
        // Without a word about it, it stays.
        Assert.Equal("develop", await SetAsync(new { project = "app", onItsOwn = true }));
        var follows = Item(await CallAsync("backlog.add", new { project = "app", prompt = "Second" })).GetProperty("id").GetString()!;
        Assert.Equal(("release/2", "develop"), (_service.BaseBranchOf(_service.Store.Get(id)!), _service.BaseBranchOf(_service.Store.Get(follows)!)));
        // A plan somebody sends is for the branch the item has.
        await CallAsync("backlog.setPlan", new { id = follows, revision = 0, plan = Plan("src/login") });
        Assert.Equal("develop", _service.Store.Get(follows)!.Plan!.BaseBranch);
        Assert.Null(await SetAsync(new { project = "app", baseBranch = "" }));
        Assert.Equal("bad-request", Reason(await CallAsync("backlog.planSettings", new { baseBranch = "develop" })));
    }

    [Fact]
    public async Task An_item_says_why_it_is_not_ready_and_which_item_is_in_the_way()
    {
        var one = Item(await CallAsync("backlog.add", new { project = "app", prompt = "First" }));
        Assert.Equal("entered", one.GetProperty("state").GetString());
        Assert.Equal("No plan yet", one.GetProperty("planning").GetProperty("why").GetProperty("text").GetString());
        var id = one.GetProperty("id").GetString();

        var ready = Item(await CallAsync("backlog.setPlan", new { id, revision = 0, plan = Plan("src/login") }));
        Assert.Equal("ready", ready.GetProperty("state").GetString());
        Assert.Equal("src/login", ready.GetProperty("planning").GetProperty("plan").GetProperty("touches")[0].GetString());

        var two = Item(await CallAsync("backlog.add", new { project = "app", prompt = "Second" })).GetProperty("id").GetString();
        var why = Item(await CallAsync("backlog.setPlan", new { id = two, revision = 0, plan = Plan("src/login/a.cs", "src/login/b.cs", "src/login/c.cs", "src/login/d.cs") })).GetProperty("planning").GetProperty("why");
        Assert.Equal(("overlaps", id), (why.GetProperty("code").GetString(), why.GetProperty("itemId").GetString()));
        Assert.Contains("“First”", why.GetProperty("text").GetString());

        var refused = await CallAsync("backlog.start", new { id = two, revision = 1 });
        Assert.Equal("not-ready", Reason(refused));
        Assert.Contains("“First” changes 4 of the same files", refused.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal("changed", Reason(await CallAsync("backlog.start", new { id, revision = 0 })));
        Assert.True(Item(await CallAsync("backlog.start", new { id, revision = 1 })).GetProperty("planning").GetProperty("startAsked").GetBoolean());
        // An agent's word puts it first; only a window's lets it pass the limit.
        Assert.False(_service.Store.Get(id!)!.MayPassLimit);
        await CallAsync("backlog.start", new { id, revision = 1, window = true });
        Assert.True(_service.Store.Get(id!)!.MayPassLimit);
    }

    [Fact]
    public async Task An_item_that_waits_names_the_files_in_common_and_what_brings_each()
    {
        async Task<string> Add(params string[] touches)
        {
            var id = Item(await CallAsync("backlog.add", new { project = "app", prompt = "x" })).GetProperty("id").GetString()!;
            await CallAsync("backlog.setPlan", new { id, revision = 0, plan = Plan(touches) });
            return id;
        }
        var one = await Add("src/a.cs", "src/b.cs");
        _service.Store.Put(_service.Store.Get(one)! with { ChangedPaths = ["src/b.cs", "src/c.cs", "src/d.cs", "src/e.cs"] });
        var two = await Add("src/a.cs", "src/b.cs", "src/c.cs", "src/d.cs");
        var why = Planning(two).GetProperty("why");
        Assert.Equal(("overlaps", one, 4), (why.GetProperty("code").GetString(), why.GetProperty("itemId").GetString(), why.GetProperty("filesTotal").GetInt32()));
        Assert.Equal(["src/a.cs plan plan", "src/b.cs plan both", "src/c.cs plan branch", "src/d.cs plan branch"],
            why.GetProperty("files").EnumerateArray().Select(f => $"{f.GetProperty("path").GetString()} {f.GetProperty("by").GetString()} {f.GetProperty("otherBy").GetString()}"));

        // Any other reason has none.
        var three = Item(await CallAsync("backlog.add", new { project = "app", prompt = "x" })).GetProperty("id").GetString()!;
        Assert.Equal(JsonValueKind.Null, Planning(three).GetProperty("why").GetProperty("files").ValueKind);
    }

    [Fact]
    public async Task An_item_that_changes_nothing_says_so_until_a_change_of_it_was_seen()
    {
        async Task<bool> NoFile(string id) => (await CallAsync("backlog.list", new { })).GetProperty("result").GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == id).GetProperty("planning").GetProperty("changesNoFile").GetBoolean();
        var id = Item(await CallAsync("backlog.add", new { project = "app", prompt = "Report" })).GetProperty("id").GetString()!;
        Assert.False(await NoFile(id));
        await CallAsync("backlog.setPlan", new { id, revision = 0, plan = new { commit = Commit, summary = "read", touches = Array.Empty<string>(), changesNothing = true } });
        Assert.True(await NoFile(id));
        _service.Store.Put(_service.Store.Get(id)! with { ChangedPaths = ["src/one"] });
        Assert.False(await NoFile(id));
    }

    [Fact]
    public async Task Medium_is_normal_wherever_a_priority_is_told()
    {
        async Task<string?> Priority(string method, object args) => Item(await CallAsync(method, args)).GetProperty("priority").GetString();
        var id = Item(await CallAsync("backlog.add", new { project = "app", prompt = "First", priority = "medium" })).GetProperty("id").GetString();
        Assert.Equal(BacklogPriority.Normal, _service.Store.Get(id!)!.Priority);
        Assert.Equal("low", await Priority("backlog.update", new { id, priority = "low" }));
        Assert.Equal("normal", await Priority("backlog.update", new { id, priority = "medium" }));
        Assert.Equal("high", await Priority("backlog.reorder", new { id, position = "top", priority = "high" }));
        Assert.Equal("normal", await Priority("backlog.reorder", new { id, position = "top", priority = "medium" }));
        foreach (var (method, args) in new (string, object)[]
            { ("backlog.add", new { project = "app", prompt = "x", priority = "asap" }), ("backlog.update", new { id, priority = "asap" }), ("backlog.reorder", new { id, position = "top", priority = "asap" }) })
            Assert.Contains("urgent, high, normal", (await CallAsync(method, args)).GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_ready_item_goes_back_to_entered_and_says_so_until_it_may_go_on()
    {
        var id = Item(await CallAsync("backlog.add", new { project = "app", prompt = "First" })).GetProperty("id").GetString();
        await CallAsync("backlog.setPlan", new { id, revision = 0, plan = Plan("src/login") });
        Assert.Equal("bad-request", Reason(await CallAsync("backlog.hold", new { id })));
        var held = Item(await CallAsync("backlog.hold", new { id, held = true }));
        Assert.Equal(("entered", "held"), (held.GetProperty("state").GetString(), held.GetProperty("planning").GetProperty("why").GetProperty("code").GetString()));
        Assert.Equal("not-ready", Reason(await CallAsync("backlog.start", new { id, revision = 1 })));
        Assert.Equal("ready", Item(await CallAsync("backlog.hold", new { id, held = false })).GetProperty("state").GetString());
    }

    [Fact]
    public async Task What_can_not_be_used_is_refused_with_a_reason()
    {
        var id = Item(await CallAsync("backlog.add", new { project = "app", prompt = "First" })).GetProperty("id").GetString();
        Assert.Equal("bad-plan", Reason(await CallAsync("backlog.setPlan", new { id, revision = 0, plan = Plan("../other") })));
        Assert.Equal("changed", Reason(await CallAsync("backlog.setPlan", new { id, revision = 3, plan = Plan("src") })));
        Assert.Equal("bad-request", Reason(await CallAsync("backlog.setPlan", new { id, plan = Plan("src") })));
        Assert.Equal("no-planner", Reason(await CallAsync("backlog.planNow", new { id })));
        Assert.Equal("not-waiting", Reason(await CallAsync("backlog.finish", new { id, landed = true })));
        Assert.Equal("bad-request", Reason(await CallAsync("backlog.planSettings", new { project = "app", shared = new[] { new { path = "../x", merge = "y" } } })));
    }

    [Fact]
    public async Task A_plans_question_is_answered_in_the_window_and_no_agent_takes_it_away()
    {
        var id = Item(await CallAsync("backlog.add", new { project = "app", prompt = "First" })).GetProperty("id").GetString();
        var asks = new { commit = Commit, summary = "do it", touches = new[] { "src" }, questions = new[] { "which?" } };
        Assert.Equal("question", Item(await CallAsync("backlog.setPlan", new { id, revision = 0, plan = asks })).GetProperty("planning").GetProperty("why").GetProperty("code").GetString());
        Assert.Equal("question", Reason(await CallAsync("backlog.setPlan", new { id, revision = 1, plan = Plan("src") })));
        Assert.True((await AnswerAsync(id!, "this", window: false)).TryGetProperty("error", out _));
        Assert.False(_service.Store.Get(id!)!.PlanAnswered);
        Assert.Equal("question", Reason(await CallAsync("backlog.update", new { id, prompt = "Something else" })));
        Assert.Null(Reason(await AnswerAsync(id!, "this")));
        Assert.True(Planning(id!).GetProperty("asked").GetBoolean());

        // Answered, and this host has no planner: an agent may send the plan that follows from it, but not over the next question.
        Assert.Equal("question", Item(await CallAsync("backlog.setPlan", new { id, revision = 2, plan = asks })).GetProperty("planning").GetProperty("why").GetProperty("code").GetString());
        Assert.Equal("question", Reason(await CallAsync("backlog.setPlan", new { id, revision = 3, plan = Plan("src") })));
        Assert.True(Planning(id!).GetProperty("asks").GetBoolean());
        await AnswerAsync(id!, "this");
        var planning = Planning(id!);
        Assert.False(planning.GetProperty("asks").GetBoolean());
        Assert.True(planning.GetProperty("answered").GetBoolean());
        Assert.Contains("You answered", planning.GetProperty("why").GetProperty("text").GetString());

        // With a planner the answer went to that one.
        _service.PlanWriter = new SlowWriter(new TaskCompletionSource<PlanAnswer>());
        Assert.Equal("question", Reason(await CallAsync("backlog.setPlan", new { id, revision = 4, plan = Plan("src") })));
        _service.PlanWriter = null;
        Assert.Equal("ready", Item(await CallAsync("backlog.setPlan", new { id, revision = 4, plan = Plan("src") })).GetProperty("state").GetString());
    }

    [Fact]
    public async Task An_agent_goes_on_where_the_planner_failed_with_the_answer()
    {
        var id = Item(await CallAsync("backlog.add", new { project = "app", prompt = "First" })).GetProperty("id").GetString()!;
        await CallAsync("backlog.setPlan", new { id, revision = 0, plan = new { commit = Commit, summary = "do it", touches = new[] { "src" }, questions = new[] { "which?" } } });
        _service.PlanWriter = new SlowWriter(new TaskCompletionSource<PlanAnswer>());
        await AnswerAsync(id, "this");
        _service.Store.Put(_service.Store.Get(id)! with { PlanAskedAt = null, PlanProblem = "The planning agent gave no answer" });
        Assert.Equal("ready", Item(await CallAsync("backlog.setPlan", new { id, revision = 2, plan = Plan("src") })).GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_plan_says_what_it_offers_beside_its_questions_and_what_does_not_fit_is_refused()
    {
        var id = Item(await CallAsync("backlog.add", new { project = "app", prompt = "First" })).GetProperty("id").GetString()!;
        object Asking(string recommended) => new
        {
            commit = Commit, summary = "do it", touches = new[] { "src" },
            questions = new object[] { "Anything else?", new { question = "Which store?", options = new object[] { new { label = "SQLite", detail = "One file" }, "Postgres" }, recommended, why = "It is there already" } },
        };
        Assert.Equal("bad-plan", Reason(await CallAsync("backlog.setPlan", new { id, revision = 0, plan = Asking("MySQL") })));
        var plan = Item(await CallAsync("backlog.setPlan", new { id, revision = 0, plan = Asking("SQLite") })).GetProperty("planning").GetProperty("plan");
        Assert.Equal(["Anything else?", "Which store?"], plan.GetProperty("questions").EnumerateArray().Select(q => q.GetString()));
        var choices = Assert.Single(plan.GetProperty("choices").EnumerateArray());
        Assert.Equal(("Which store?", "SQLite", "It is there already", 2), (choices.GetProperty("question").GetString(), choices.GetProperty("recommended").GetString(), choices.GetProperty("why").GetString(), choices.GetProperty("options").GetArrayLength()));
    }

    [Fact]
    public async Task A_question_of_the_planner_gives_way_to_a_plan_of_whoever_added_the_item_and_of_nobody_else()
    {
        var (adder, other) = ("p-" + Guid.NewGuid(), "p-" + Guid.NewGuid());
        var (its, others) = (ProcessTokens.Issue(adder), ProcessTokens.Issue(other));
        try
        {
            async Task<string> Asked(string? token, bool window = false, string by = "sonnet")
            {
                var id = Item(await CallAsync("backlog.add", new { project = "app", prompt = "First", callerToken = token }, window)).GetProperty("id").GetString()!;
                var plan = new WorkPlan { Revision = 0, Summary = "s", Touches = ["src"], Questions = ["Paste the file?"], CheckedCommit = Commit, CheckedAt = DateTime.UnixEpoch, WrittenBy = by, WrittenAt = DateTime.UnixEpoch };
                Assert.Equal(BacklogService.Outcome.Done, _service.SetPlan(id, plan, 0).Outcome);
                return id;
            }
            async Task<string?> Send(string id, string? token, int revision = 1) =>
                Reason(await CallAsync("backlog.setPlan", new { id, revision, plan = Plan("src/" + id), callerToken = token }));

            var id = await Asked(its);
            Assert.Equal("question", await Send(id, others));
            Assert.Equal("question", await Send(id, null));
            Assert.Null(await Send(id, its));
            Assert.Empty(_service.Store.Get(id)!.Plan!.Questions);

            // Added by a program outside a terminal, as by a source.
            id = await Asked(null);
            Assert.Equal("question", await Send(id, its));
            Assert.Null(await Send(id, null));

            // What a source brought is a program's; of an older build's item nobody knows whose it is.
            id = await Asked(null);
            _service.Store.Put(_service.Store.Get(id)! with { AddedBy = null });
            Assert.Equal("question", await Send(id, null));
            _service.Store.Put(_service.Store.Get(id)! with { Source = new BacklogSource("worktrack", "t", null, "src_1") });
            Assert.Null(await Send(id, null));

            // The user's own item, and a question somebody sent on purpose.
            id = await Asked(null, window: true);
            Assert.Equal("question", await Send(id, its));
            Assert.Equal("question", await Send(id, null));
            Assert.Equal("question", await Send(await Asked(its, by: WorkPlan.Client), its));

            // What the user has answered is not taken from them.
            _service.PlanWriter = new SlowWriter(new TaskCompletionSource<PlanAnswer>());
            id = await Asked(its);
            await AnswerAsync(id, "No");
            Assert.Equal("question", await Send(id, its, revision: 2));
        }
        finally
        {
            ProcessTokens.Revoke(adder);
            ProcessTokens.Revoke(other);
        }
    }

    [Fact]
    public async Task What_waits_behind_a_put_back_item_says_so_and_that_one_says_how_many()
    {
        async Task<string> AddAsync(string title, params string[] needs)
        {
            var id = Item(await CallAsync("backlog.add", new { project = "app", prompt = title })).GetProperty("id").GetString()!;
            Assert.Null(Reason(await CallAsync("backlog.setPlan", new { id, revision = 0, plan = new { commit = Commit, summary = "s", touches = new[] { title }, dependsOn = needs } })));
            return id;
        }
        string Text(string id) => Planning(id).GetProperty("why").GetProperty("text").GetString()!;
        var x = await AddAsync("First");
        var direct = await AddAsync("Second", x);
        var second = await AddAsync("Third", direct);
        Assert.Equal("Waits until the work of “First” is on main", Text(direct));

        await CallAsync("backlog.hold", new { id = x, held = true }, window: true);
        const string behind = "You put back “First”, which it waits behind, so its turn may never come";
        Assert.Equal("You put it back; it waits until you let it go on. 2 items wait behind it", Text(x));
        Assert.Equal($"Waits until the work of “First” is on main. {behind}", Text(direct));
        Assert.Equal($"Waits until the work of “Second” is on main. {behind}", Text(second));
        Assert.Equal(behind, Planning(second).GetProperty("waitsBehind").GetString());

        await CallAsync("backlog.setPlan", new { id = direct, revision = 1, plan = Plan("Second") });
        Assert.Equal("You put it back; it waits until you let it go on", Text(x));
        Assert.Equal("Waits until the work of “Second” is on main", Text(second));
    }

    [Fact]
    public async Task An_item_that_moves_here_is_added_put_back_and_leaves_only_while_it_is_held()
    {
        var added = Item(await CallAsync("backlog.add", new { project = "app", prompt = "First", held = true }));
        var id = added.GetProperty("id").GetString();
        Assert.Equal("held", added.GetProperty("planning").GetProperty("why").GetProperty("code").GetString());
        // Whoever moves it must know whether to let it go on where it stays.
        Assert.True((await CallAsync("backlog.hold", new { id, held = true, move = "m-1" })).GetProperty("result").GetProperty("wasHeld").GetBoolean());
        // Put back, it is held as it was before.
        Assert.Null(Reason(await CallAsync("backlog.hold", new { id, held = false, move = "m-1" })));
        Assert.NotNull(_service.Store.Get(id!)!.HeldAt);
        Assert.Null(Reason(await CallAsync("backlog.hold", new { id, held = false })));
        Assert.False((await CallAsync("backlog.hold", new { id, held = true, move = "m-2" })).GetProperty("result").GetProperty("wasHeld").GetBoolean());

        _service.Store.Put(_service.Store.Get(id!)! with { State = BacklogStates.Running, ProcessId = "p-1" });
        Assert.NotNull(Reason(await CallAsync("backlog.remove", new { id, ifHeld = true })));
        Assert.NotNull(_service.Store.Get(id!));
        _service.Store.Put(_service.Store.Get(id!)! with { State = BacklogStates.Entered, ProcessId = null });
        Assert.Equal("not-moving", Reason(await CallAsync("backlog.hold", new { id, held = false, move = "m-1" })));
        Assert.Null(Reason(await CallAsync("backlog.hold", new { id, held = false, move = "m-2" })));
        Assert.Equal("not-queued", Reason(await CallAsync("backlog.remove", new { id, ifHeld = true })));
        await CallAsync("backlog.hold", new { id, held = true });
        Assert.Null(Reason(await CallAsync("backlog.remove", new { id, ifHeld = true })));
        Assert.Null(_service.Store.Get(id!));
    }

    [Fact]
    public async Task A_host_says_how_much_room_it_has_or_why_it_can_not_run_the_work()
    {
        async Task<BacklogFit> Fit(string project = "origin:github.com/acme/app") =>
            (await CallAsync("backlog.fit", new { project, agent = "claude" })).GetProperty("result").Deserialize<BacklogFit>()!;
        _service.ProjectRoot = _ => "/w/app";
        _handler.HasAgent = _ => true;
        Assert.Equal(new BacklogFit(null, true, null, "0 of 2 agents running", IsFree: true, TakesFiles: false), await Fit());
        // Two of its own that are ready go before one that no host was chosen for.
        var own = new List<string?>();
        foreach (var prompt in new[] { "x", "y" })
            own.Add((await CallAsync("backlog.add", new { project = "origin:github.com/acme/app", prompt })).GetProperty("result").GetProperty("item").GetProperty("id").GetString());
        foreach (var id in own) _service.Store.Put(_service.Store.Get(id!)! with { State = BacklogStates.Ready });
        Assert.Equal((true, false), ((await Fit()).HasPlace, (await Fit()).IsFree));
        foreach (var id in own) await CallAsync("backlog.remove", new { id });

        _handler.Measure = _ => Task.FromResult(new HostResourcesResponse("box", "linux", null, 8, 1000, 2, 700, 0, [], null));
        var measured = await Fit();
        Assert.Equal(0.7, measured.Load!.Value, 3);
        Assert.Equal("0 of 2 agents running, processor 25% busy, memory 70% full", measured.Text);
        _handler.Measure = _ => throw new IOException("no /proc");
        Assert.Null((await Fit()).Load);

        Assert.Equal(BacklogFitRefusals.NoProject, (await Fit("origin:github.com/acme/other")).Refusal);
        _handler.HasAgent = _ => false;
        Assert.Equal(BacklogFitRefusals.NoAgent, (await Fit()).Refusal);
        _handler.HasAgent = _ => true;
        await CallAsync("backlog.pause", new { });
        Assert.Equal(BacklogFitRefusals.Paused, (await Fit()).Refusal);
        Assert.Equal("bad-request", Reason(await CallAsync("backlog.fit", new { project = "app", agent = "nobody" })));
    }

    private sealed class SlowWriter(TaskCompletionSource<PlanAnswer> answer) : IPlanWriter
    {
        public readonly TaskCompletionSource Began = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<PlanAnswer> WriteAsync(PlanRequest request, string folder, string commit, CancellationToken ct)
        {
            Began.TrySetResult();
            return answer.Task;
        }
        public Task<OverviewAnswer> LookOverAsync(OverviewRequest request, string folder, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task An_item_being_planned_says_since_when_and_only_for_as_long_as_it_is()
    {
        var answer = new TaskCompletionSource<PlanAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new SlowWriter(answer);
        _service.PlanWriter = writer;
        _service.ReadMain = (_, _, _) => Task.FromResult(new MainNow(BacklogMain.NoGit, []));
        _service.ProjectRoot = _ => _temp.Path;
        var id = Item(await CallAsync("backlog.add", new { project = "app", prompt = "First" })).GetProperty("id").GetString();
        async Task<JsonElement> Planning() => (await CallAsync("backlog.list", new { })).GetProperty("result").GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == id).GetProperty("planning");
        Assert.False((await Planning()).TryGetProperty("since", out _));

        var planned = _service.PlanNextAsync(CancellationToken.None);
        await writer.Began.Task.WaitAsync(TestTimeouts.Hang);
        var during = await Planning();
        Assert.True(during.GetProperty("now").GetBoolean());
        Assert.Equal(new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), during.GetProperty("since").GetInt64());

        answer.SetResult(new PlanAnswer(null, "It gave no answer"));
        Assert.True(await planned.WaitAsync(TestTimeouts.Hang));
        var after = await Planning();
        Assert.False(after.GetProperty("now").GetBoolean());
        Assert.False(after.TryGetProperty("since", out _));
        Assert.Equal("It gave no answer", after.GetProperty("problem").GetString());
    }

    [Fact]
    public async Task Settings_are_read_and_changed_with_one_call()
    {
        var plans = (await CallAsync("backlog.planSettings", new { project = "app" })).GetProperty("result").GetProperty("plans");
        Assert.True(plans.GetProperty("onItsOwn").GetBoolean());
        var usual = plans.GetProperty("shared").GetArrayLength();
        plans = (await CallAsync("backlog.planSettings", new { onItsOwn = false, project = "app", shared = new[] { new { path = "docs/states", merge = "Write it again" } } })).GetProperty("result").GetProperty("plans");
        Assert.False(plans.GetProperty("onItsOwn").GetBoolean());
        Assert.Equal(usual + 1, plans.GetProperty("shared").GetArrayLength());
        Assert.False((await CallAsync("backlog.list", new { })).GetProperty("result").GetProperty("plans").GetProperty("onItsOwn").GetBoolean());
    }

    [Fact]
    public async Task What_changed_is_shown_without_the_files_shared_since()
    {
        var id = Item(await CallAsync("backlog.add", new { project = "app", prompt = "First" })).GetProperty("id").GetString()!;
        await CallAsync("backlog.setPlan", new { id, revision = 0, plan = Plan("src", "docs") });
        _service.MainMoved(_service.Store.Get(id)!.Project, new string('b', 40), _ => ["docs/DESIGN.md", "src/a.cs"]);
        await CallAsync("backlog.planSettings", new { project = "app", shared = new[] { new { path = "docs/DESIGN.md", merge = "Keep both changes." } } });
        var listed = (await CallAsync("backlog.list", new { })).GetProperty("result").GetProperty("items")[0].GetProperty("planning");
        Assert.Equal(1, listed.GetProperty("plan").GetProperty("changedSinceTotal").GetInt32());
        Assert.Equal("src/a.cs", listed.GetProperty("plan").GetProperty("changedSince")[0].GetString());
    }
}
