using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>The task picture's facts: what waits for what, where each task stands, and which one holds up the most.</summary>
public sealed class BacklogTaskGraphTests
{
    private static readonly DateTime Now = new(2026, 12, 28, 9, 0, 0, DateTimeKind.Utc);
    private static readonly SharedFiles Shared = SharedFiles.For([]);

    private static WorkPlan Plan(string[] touches, params string[] needs) => new()
    {
        Revision = 0, Summary = "s", Touches = touches, DependsOn = needs, CheckedCommit = "c1", CheckedAt = Now, WrittenBy = "claude", WrittenAt = Now,
    };

    private static string[] Files(string folder) => [.. Enumerable.Range(0, BacklogReadiness.MaxCommonFiles + 1).Select(i => $"{folder}/{i}.cs")];
    private static TaskWait Needs(string from, string to, bool open = true) => new(from, to, OnFiles: false, open);
    private static TaskWait SameFiles(string from, string to) => new(from, to, OnFiles: true, Open: true, 4);

    private static BacklogItem Item(string state, string? landing = null, string title = "t") => new()
    {
        Id = "a", Project = "p", ProjectName = "p", Prompt = "do it", Title = title, State = state, Landing = landing,
    };

    private static List<TaskWait> WaitsOf(PlannedItem item, bool waits, params PlannedItem[] others) =>
        [.. BacklogTaskGraph.WaitsOf(item, waits, others.Append(item).ToDictionary(i => i.Id), Shared)];

    [Fact]
    public void A_task_shows_every_reason_it_waits_not_only_the_first()
    {
        var a = new PlannedItem("a", "r", Plan(Files("src"), "b", "c"), Holds: false, [], Landed: false);
        var b = new PlannedItem("b", "r", Plan(["docs"]), Holds: true, [], Landed: false);
        var c = new PlannedItem("c", "r", Plan(["web"]), Holds: false, [], Landed: true);
        var d = new PlannedItem("d", "r", Plan(Files("src")), Holds: true, [], Landed: false);
        var elsewhere = new PlannedItem("e", "other", Plan(Files("src")), Holds: true, [], Landed: false);

        // The rule itself stops at the first.
        Assert.Equal((NotReady.WaitsFor, "b"), (BacklogReadiness.Weigh(a, [a, b, c, d], Shared).Why, BacklogReadiness.Weigh(a, [a, b, c, d], Shared).ItemId));
        Assert.Equal([Needs("b", "a"), Needs("c", "a", open: false), new("d", "a", true, true, 4)], WaitsOf(a, true, b, c, d, elsewhere));
        // Once it has started it waits for nothing; the order it was made in stays.
        Assert.Equal([Needs("b", "a", open: false), Needs("c", "a", open: false)], WaitsOf(a, false, b, c, d));
    }

    [Fact]
    public void Before_it_has_a_plan_a_task_waits_for_what_the_overview_says_it_needs()
    {
        var a = new PlannedItem("a", "r", null, Holds: false, [], Landed: false, Needs: ["b", "gone"]);
        var b = new PlannedItem("b", "r", Plan(["src"]), Holds: true, [], Landed: false);
        Assert.Equal([Needs("b", "a")], WaitsOf(a, true, b));
        // The user asked for its plan now: the rule keeps it waiting for that only, and so does the picture.
        Assert.Empty(WaitsOf(a with { PlanAsked = true }, true, b));
        Assert.Empty(WaitsOf(a, false, b));
    }

    [Fact]
    public void A_same_file_wait_that_the_results_imply_is_left_out()
    {
        TaskWait[] all = [Needs("a", "b"), Needs("b", "c"), SameFiles("a", "c"), SameFiles("d", "c")];
        Assert.Equal([Needs("a", "b"), Needs("b", "c"), SameFiles("d", "c")], BacklogTaskGraph.WithoutImplied(all));
        // A result that is there already holds nothing up, so it implies nothing.
        Assert.Contains(SameFiles("a", "c"), BacklogTaskGraph.WithoutImplied([Needs("a", "b", open: false), Needs("b", "c"), SameFiles("a", "c")]));
    }

    [Fact]
    public void The_chain_begins_at_the_task_that_holds_up_the_most_and_waits_for_none()
    {
        TaskWait[] all = [Needs("a", "b"), Needs("b", "c"), SameFiles("a", "d"), Needs("x", "y"), Needs("done", "x", open: false)];
        string[] ids = ["x", "y", "a", "b", "c", "d", "done"];
        var chain = BacklogTaskGraph.LongestChain(ids, all)!;
        Assert.Equal(3, chain.Holds);
        Assert.Equal(["a", "b", "c"], chain.Ids);
        Assert.Equal(new Dictionary<string, int> { ["a"] = 3, ["b"] = 1, ["x"] = 1 }, BacklogTaskGraph.Holds(all));
        // One that holds up a single task is no chain worth a mark.
        Assert.Null(BacklogTaskGraph.LongestChain(["x", "y"], all));
    }

    [Fact]
    public void Two_plans_that_name_each_other_end_the_chain_instead_of_the_daemon()
    {
        TaskWait[] all = [Needs("s", "a"), Needs("a", "b"), Needs("b", "a")];
        var chain = BacklogTaskGraph.LongestChain(["s", "a", "b"], all)!;
        Assert.Equal((2, 3), (chain.Holds, chain.Ids.Count));
        Assert.Equal(1, BacklogTaskGraph.Holds(all)["a"]);
    }

    [Theory]
    [InlineData(BacklogStates.Entered, null, false, false, false, TaskStates.Waits)]
    [InlineData(BacklogStates.Entered, null, true, false, false, TaskStates.NeedsYou)]
    [InlineData(BacklogStates.Ready, null, false, false, false, TaskStates.Ready)]
    [InlineData(BacklogStates.Queued, null, false, false, false, TaskStates.Ready)]
    [InlineData(BacklogStates.Starting, null, false, false, false, TaskStates.Running)]
    [InlineData(BacklogStates.Running, null, false, false, false, TaskStates.Running)]
    [InlineData(BacklogStates.Running, null, false, true, false, TaskStates.NeedsYou)]
    [InlineData(BacklogStates.Running, null, false, false, true, TaskStates.Landing)]
    // What its agent still asks goes before what it brought to main.
    [InlineData(BacklogStates.Running, BacklogLanding.Landed, false, true, true, TaskStates.NeedsYou)]
    // Its work is on main, and its terminal is still open.
    [InlineData(BacklogStates.Running, BacklogLanding.Landed, false, false, true, TaskStates.Finished)]
    [InlineData(BacklogStates.Finished, BacklogLanding.Waiting, false, false, false, TaskStates.Landing)]
    [InlineData(BacklogStates.Finished, BacklogLanding.Landed, false, false, false, TaskStates.Finished)]
    [InlineData(BacklogStates.Finished, BacklogLanding.GivenUp, false, false, false, TaskStates.Finished)]
    [InlineData(BacklogStates.Failed, null, false, false, false, TaskStates.NeedsYou)]
    public void Each_task_stands_in_one_of_six_places(string state, string? landing, bool planAsks, bool agentAsks, bool rests, string expected) =>
        Assert.Equal(expected, TaskStates.Of(Item(state, landing), planAsks, agentAsks, rests, onMain: landing == BacklogLanding.Landed));

    [Fact]
    public void A_task_that_gave_only_its_files_up_goes_on_and_one_without_a_host_waits()
    {
        Assert.Equal(TaskStates.Running, TaskStates.Of(Item(BacklogStates.Running, BacklogLanding.Landed), false, false, false, onMain: false));
        Assert.Equal(TaskStates.Waits, TaskStates.Of(Item(BacklogStates.Queued) with { UnassignedHost = true }, false, false, false, onMain: false));
    }

    [Theory]
    [InlineData("fix(chat): the cursor jumps", TaskKinds.Fix)]
    [InlineData("Fix the cursor", TaskKinds.Fix)]
    [InlineData("feat!: tabs", TaskKinds.Feature)]
    [InlineData("Refactoring: split the page", TaskKinds.Refactoring)]
    [InlineData("docs: the picture", TaskKinds.Docs)]
    [InlineData("test(e2e): the picture", TaskKinds.Test)]
    [InlineData("Tour: the first start", TaskKinds.Other)]
    [InlineData("Fixtures for the docs: three", TaskKinds.Other)]
    [InlineData("Project page in tabs", TaskKinds.Other)]
    public void The_kind_is_read_from_how_a_title_begins(string title, string kind) => Assert.Equal(kind, TaskKinds.Of(Item(BacklogStates.Ready, title: title)));

    [Fact]
    public void What_the_tracker_says_of_the_kind_goes_before_the_title()
    {
        Assert.Equal(TaskKinds.Feature, TaskKinds.Of(Item(BacklogStates.Ready, title: "fix: x") with { SourceSaid = new("fix: x", "p", "normal", TaskKinds.Told(["ui", "type:feature"])) }));
        Assert.Null(TaskKinds.Told(["ui", "area:docs-site"]));
        Assert.Null(TaskKinds.Told(null));
    }

    [Fact]
    public void What_differs_from_the_plan_is_told_by_files()
    {
        var item = Item(BacklogStates.Finished, BacklogLanding.Landed) with { Plan = Plan(["src/a", "docs/x.md"]), ChangedPaths = ["src/a/1.cs", "web/b.ts"] };
        var d = PlanDifference.Of(item, Shared)!;
        Assert.Equal(["web/b.ts"], d.Unplanned);
        Assert.Equal(["docs/x.md"], d.Untouched);
        Assert.Null(PlanDifference.Of(item with { ChangedPaths = null }, Shared));
        // Git could not say which.
        Assert.Null(PlanDifference.Of(item with { ChangedPaths = [""] }, Shared));
        var many = PlanDifference.Of(item with { ChangedPaths = [.. Enumerable.Range(0, 50).Select(i => $"web/{i}.ts")] }, Shared)!;
        Assert.Equal((PlanDifference.Most, 50), (many.Unplanned.Count, many.UnplannedTotal));
    }

    [Fact]
    public async Task The_answer_names_states_reasons_machines_and_the_chain()
    {
        using var temp = TestTempDir.Create("backlog-graph");
        var time = new FakeTimeProvider(new DateTimeOffset(Now));
        var projects = new ProjectRegistry(null, time, home: Path.Combine(temp.Path, "home"));
        foreach (var name in new[] { "app", "web" })
            projects.Record("/w/" + name, new RepoIdentity(RepoIdentityStates.Repo, "/w/" + name, "/w/" + name, "main", false, "github.com/acme/" + name), opened: false);
        var service = new BacklogService(new BacklogStore(null), time, maxRunning: 2, plansFirst: true) { NudgeOnChange = false, Host = "basebox" };
        var handler = new BacklogRpcHandler(service, projects)
        {
            MachinesNow = () => [new("buildhost1", OutlookMachineStates.Ok, null, null, 8, 1, 2, 1,
                [new("r2", OutlookRunStates.Waiting, "suite", Terminal: new(null, "p1", null)), new("r1", OutlookRunStates.Running, "build", Terminal: new(null, "p1", null))], 2, [])],
        };

        async Task<JsonElement> AskAsync(string method, object args)
        {
            var sink = new MemoryStream();
            var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
            await handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!, CancellationToken.None);
            return JsonDocument.Parse(Encoding.UTF8.GetString(sink.ToArray())).RootElement.GetProperty("result").Clone();
        }
        async Task<string> AddAsync(string project, string title, WorkPlan plan)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            var id = (await AskAsync("backlog.add", new { project, title, prompt = title })).GetProperty("item").GetProperty("id").GetString()!;
            service.Store.Put(service.Store.Get(id)! with { Plan = plan });
            return id;
        }
        var first = await AddAsync("app", "feat: first", Plan(["src/first"]));
        service.Store.Put(service.Store.Get(first)! with { State = BacklogStates.Running, ProcessId = "p1", StartedAt = Now });
        var second = await AddAsync("app", "second", Plan(["src/second"], first));
        var third = await AddAsync("web", "third", Plan(["src"], second));

        var all = await AskAsync("backlog.graph", new { });
        var tasks = all.GetProperty("tasks").EnumerateArray().ToList();
        Assert.Equal([first, second, third], tasks.Select(t => t.GetProperty("id").GetString()));
        Assert.Equal(["running", "waits", "waits"], tasks.Select(t => t.GetProperty("state").GetString()));
        Assert.Equal([2, 1, 0], tasks.Select(t => t.GetProperty("holds").GetInt32()));
        Assert.Equal(("feature", "basebox", "buildhost1", "build"), (tasks[0].GetProperty("kind").GetString(), tasks[0].GetProperty("host").GetString(),
            tasks[0].GetProperty("run").GetProperty("machine").GetString(), tasks[0].GetProperty("run").GetProperty("label").GetString()));
        Assert.Contains("“feat: first”", tasks[1].GetProperty("reason").GetString());
        Assert.Equal([first, second, third], all.GetProperty("chains").EnumerateArray().Single().GetProperty("ids").EnumerateArray().Select(i => i.GetString()));

        // Its agent ended its turn on a question: the card says so, though the terminal itself is only ready.
        service.FactsOf = _ => new BacklogAgentFacts("ready", OwnWord: true, TurnEnded: true, WakeUps: 0, OpenQuestion: true);
        await service.TickAsync(CancellationToken.None);
        var asking = (await AskAsync("backlog.graph", new { })).GetProperty("tasks")[0];
        Assert.Equal("needs-you", asking.GetProperty("state").GetString());
        Assert.NotEqual(JsonValueKind.Null, asking.GetProperty("reason").ValueKind);

        // One project, with the task of another that it waits for.
        var web = await AskAsync("backlog.graph", new { project = "web" });
        Assert.Equal([third, second], web.GetProperty("tasks").EnumerateArray().Select(t => t.GetProperty("id").GetString()));
        Assert.Equal(second, Assert.Single(web.GetProperty("waits").EnumerateArray()).GetProperty("from").GetString());
    }
}
