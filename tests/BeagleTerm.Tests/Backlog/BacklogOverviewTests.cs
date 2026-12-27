using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>The look over everything that waits, before any of it is planned (statewalk model <c>backlog-overview</c>).</summary>
public sealed class BacklogOverviewTests : IDisposable
{
    private static readonly string Head = new('a', 40);
    private readonly TestTempDir _temp = TestTempDir.Create("backlog-overview");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 27, 9, 0, 0, TimeSpan.Zero));
    private readonly Agent _agent = new();
    private readonly BacklogService _service;

    public BacklogOverviewTests() => _service = new(new BacklogStore(null), _time, 5, plansFirst: true)
    {
        NudgeOnChange = false,
        PlanWriter = _agent,
        PlanFolders = new Copies(_temp.Path),
        ReadMain = (_, _, _) => Task.FromResult(new MainNow(Head, [])),
        ProjectRoot = _ => _temp.Path,
    };
    public void Dispose() => _temp.Dispose();

    private sealed class Copies(string root) : IBacklogWorktrees
    {
        public Task<BacklogWorktree?> CreateAsync(string checkout, string itemId, CancellationToken ct, Func<BacklogWorktree, bool>? record = null, string? at = null)
        {
            var planned = new BacklogWorktree(Path.Combine(root, itemId), "plan/" + itemId, at!, checkout);
            if (record is not null && !record(planned)) throw new BacklogWorktreeNotRecordedException();
            return Task.FromResult<BacklogWorktree?>(planned);
        }
        public Task<string> CleanupAsync(BacklogWorktree worktree, CancellationToken ct) => Task.FromResult("removed");
    }

    /// <summary>Measured room, so that more than one agent may plan at a time.</summary>
    private sealed class Roomy : IBacklogCapacity
    {
        public string Name => "test";
        public BacklogRoom Check(BacklogItem item) => new(BacklogRoom.Free, null);
        public Task<IBacklogGrant?> AcquireAsync(BacklogItem item, CancellationToken ct) => Task.FromResult<IBacklogGrant?>(null);
    }

    private sealed class Agent : IPlanWriter
    {
        public readonly List<string> Planned = [];
        public readonly List<string[]> LookedOver = [];
        public Func<OverviewRequest, OverviewAnswer> Overview = _ => new(null, "The planning agent gave no answer");
        public Task<PlanAnswer> WriteAsync(PlanRequest request, string folder, string commit, CancellationToken ct)
        {
            Planned.Add(request.Item.Id);
            return Task.FromResult(new PlanAnswer(APlan("src/" + request.Item.Id), Use: new PlanUse(1, 1, 10, 0, 1, null)));
        }
        public Task<OverviewAnswer> LookOverAsync(OverviewRequest request, string folder, CancellationToken ct)
        {
            LookedOver.Add([.. request.Unplanned.Select(i => i.Id)]);
            return Task.FromResult(Overview(request));
        }
    }

    private static WorkPlan APlan(params string[] touches) => new() { Revision = 0, Summary = "x", Touches = touches, CheckedCommit = Head, CheckedAt = default, WrittenBy = "agent", WrittenAt = default };

    private static OverviewAnswer Says(OverviewRequest request, params (string Id, string[] Needs)[] needs)
    {
        var notes = request.Unplanned.ToDictionary(i => i.Id, _ => OverviewNote.Nothing);
        foreach (var (id, of) in needs) notes[id] = new OverviewNote(of);
        return new(notes, Use: new PlanUse(1, 1, 5, 0, 1, null));
    }

    private string Add(string priority = BacklogPriority.Normal)
    {
        _time.Advance(TimeSpan.FromMilliseconds(1));
        return _service.Add(new BacklogService.AddRequest("a", "a", BacklogAgents.Claude, "do it", null, null, priority, null, null, null)).Item!.Id;
    }

    private BacklogItem Item(string id) => _service.Store.Get(id)!;
    private string? Why(string id) => _service.NotReadyBecause(Item(id))?.Why;
    private void Land(string id) => _service.Store.Put(Item(id) with { State = BacklogStates.Finished, Landing = BacklogLanding.Landed });
    private Task<bool> PlanNext() => _service.PlanNextAsync(CancellationToken.None);

    [Fact]
    public async Task One_look_covers_all_that_waits_and_an_item_is_planned_once_what_it_needs_is_on_main()
    {
        var (first, second, third) = (Add(), Add(), Add());
        _agent.Overview = r => Says(r, (first, [third]));
        while (await PlanNext()) { }
        Assert.Equal([[first, second, third]], _agent.LookedOver);
        Assert.Equal([second, third], _agent.Planned);
        Assert.Equal((NotReady.WaitsFor, third), (Why(first), _service.NotReadyBecause(Item(first))!.ItemId));
        // What the look used is counted with the item whose turn it was.
        Assert.Equal(5, Item(first).PlanUse!.InputTokens);

        Land(third);
        Assert.True(await PlanNext());
        Assert.Equal([second, third, first], _agent.Planned);
        Assert.Single(_agent.LookedOver);
    }

    [Theory]
    [InlineData("given-up")]
    [InlineData("removed")]
    [InlineData("held")]
    [InlineData("start-failed")]
    [InlineData("start-cut-off")]
    public async Task An_item_does_not_wait_for_one_that_will_not_come(string what)
    {
        var (first, second) = (Add(), Add(BacklogPriority.Low));
        _agent.Overview = r => Says(r, (first, [second]));
        while (await PlanNext()) { }
        Assert.Equal(NotReady.WaitsFor, Why(first));
        if (what == "given-up") _service.Store.Put(Item(second) with { State = BacklogStates.Failed, Landing = BacklogLanding.GivenUp });
        else if (what == "start-failed") _service.Store.Put(Item(second) with { State = BacklogStates.Failed });
        else if (what == "start-cut-off") _service.Store.Put(Item(second) with { State = BacklogStates.Failed, MayBeRunning = true });
        else if (what == "removed") _service.Remove(second);
        else _service.SetHeld(second, held: true);
        Assert.True(await PlanNext());
        Assert.Contains(first, _agent.Planned);
    }

    [Fact]
    public async Task Items_that_would_wait_for_each_other_go_one_after_the_other()
    {
        var (first, second, third) = (Add(), Add(), Add());
        _agent.Overview = r => Says(r, (first, [second]), (second, [third]), (third, [first]));
        // The first in line waits for none of them, and with its plan the ring is open.
        while (await PlanNext()) { }
        Assert.Equal([first], _agent.Planned);
        Land(first);
        while (await PlanNext()) { }
        Assert.Equal([first, third], _agent.Planned);
        Land(third);
        while (await PlanNext()) { }
        Assert.Equal([first, third, second], _agent.Planned);

        // Nor does one wait for an item whose plan, written later, waits for it.
        var (early, late) = (Add(), Add());
        _agent.Overview = r => Says(r, (early, [late]));
        _service.SetPlan(late, APlan("doc") with { DependsOn = [early] }, 0);
        while (await PlanNext()) { }
        Assert.Contains(early, _agent.Planned);
    }

    [Fact]
    public async Task An_item_that_comes_is_looked_over_with_the_others_when_its_turn_comes_and_they_keep_their_plans()
    {
        var (first, second) = (Add(), Add());
        _agent.Overview = r => Says(r);
        while (await PlanNext()) { }
        var (third, fourth) = (Add(), Add());
        while (await PlanNext()) { }
        Assert.Equal([[first, second], [third, fourth]], _agent.LookedOver);
        Assert.Equal([first, second, third, fourth], _agent.Planned);
    }

    [Fact]
    public async Task A_later_look_leaves_what_was_said_of_an_item_that_still_waits()
    {
        var (first, second) = (Add(), Add());
        _agent.Overview = r => r.Unplanned[0].Id == first ? Says(r, (first, [second])) : Says(r);
        while (await PlanNext()) { }
        var third = Add();
        while (await PlanNext()) { }
        Assert.Equal([[first, second], [third]], _agent.LookedOver);
        Assert.Equal([second, third], _agent.Planned);
        Assert.Equal(NotReady.WaitsFor, Why(first));
    }

    [Fact]
    public async Task What_was_said_of_a_task_changed_meanwhile_is_not_taken_and_the_item_is_looked_at_again()
    {
        var (first, second) = (Add(), Add());
        var looks = 0;
        _agent.Overview = r =>
        {
            if (looks++ > 0) return Says(r);
            _service.Update(first, null, null, "do something else");
            return Says(r, (first, [second]));
        };
        Assert.True(await PlanNext());
        Assert.Equal(2, looks);
        Assert.Empty(Item(first).Overview!.Needs);
        Assert.Equal([first], _agent.Planned);
        // A change after it drops what was said.
        _service.Update(first, null, null, "do a third thing");
        Assert.Null(Item(first).Overview);
    }

    [Fact]
    public async Task A_look_that_fails_keeps_nobody_waiting()
    {
        var (first, second) = (Add(), Add());
        Assert.True(await PlanNext());
        Assert.Equal([first], _agent.Planned);
        Assert.Null(Item(second).Overview);
        _agent.Overview = _ => throw new IOException("away");
        while (await PlanNext()) { }
        Assert.Equal([first, second], _agent.Planned);
        Assert.Null(Item(second).PlanProblem);
    }

    [Fact]
    public async Task A_look_that_never_reached_the_agent_is_tried_again_later_and_says_why()
    {
        var (first, second) = (Add(), Add());
        _agent.Overview = _ => new(null, "update it", Begun: false);
        while (await PlanNext()) { }
        Assert.Empty(_agent.Planned);
        Assert.Equal("update it", Item(first).PlanProblem);
        Assert.Empty(Item(first).PlanLooks!);
        _agent.Overview = r => Says(r, (first, [second]));
        _time.Advance(BacklogService.PlanRetry);
        while (await PlanNext()) { }
        // No plan of its own yet that would clear what went wrong.
        Assert.Equal([second], _agent.Planned);
        Assert.Equal(NotReady.WaitsFor, Why(first));
        Assert.Null(Item(first).PlanProblem);
    }

    [Fact]
    public async Task What_the_user_waits_for_and_a_lone_item_are_planned_without_a_look()
    {
        var lone = Add();
        Assert.True(await PlanNext());
        var urgent = Add(BacklogPriority.Urgent);
        Assert.True(await PlanNext());
        var asked = Add(BacklogPriority.Low);
        _service.AskForPlan(asked);
        Assert.True(await PlanNext());
        Assert.Equal([lone, urgent, asked], _agent.Planned);
        Assert.Empty(_agent.LookedOver);
    }

    [Fact]
    public async Task While_an_agent_looks_the_others_wait_for_its_answer()
    {
        _service.Capacity = new Roomy();
        var (first, second) = (Add(), Add());
        var inner = true;
        _agent.Overview = r =>
        {
            Assert.True(_service.IsPlanning(first));
            Assert.Single(Item(first).PlanLooks!); // counted while it goes on, for a daemon that dies over it
            inner = PlanNext().GetAwaiter().GetResult();
            return Says(r);
        };
        Assert.True(await PlanNext());
        Assert.False(inner);
        Assert.Single(_agent.LookedOver);
        Assert.Equal([first], _agent.Planned);
        Assert.NotNull(Item(second).Overview);
    }

    [Fact]
    public void An_answer_is_read_and_ids_nobody_gave_are_dropped()
    {
        BacklogItem Of(string id) => new() { Id = id, Project = "a", ProjectName = "a", Agent = BacklogAgents.Claude, Prompt = new string('x', 5000), Title = "title of " + id, CreatedAt = default };
        var request = new OverviewRequest([Of("a"), Of("b"), Of("c")], [Of("d") with { State = BacklogStates.Running, Plan = APlan("src/d") }, Of("e") with { Overview = new OverviewNote([], new("One writer", ["e"])) }]);
        var notes = BacklogOverview.Read("""
            Here: {"items":[{"id":"a","needs":["d","a","x"],"refactorFirst":{"what":"One reader","serves":["a","b","x"]}},
            {"id":"b","needs":[],"refactorFirst":{"what":"For nobody here","serves":["x"]}},{"id":"d","needs":["a"]}]}
            """, request)!;
        Assert.Equal(["a", "b", "c"], notes.Keys.Order());
        Assert.Equal(["d"], notes["a"].Needs);
        Assert.Equal(("One reader", 2), (notes["a"].RefactorFirst!.What, notes["a"].RefactorFirst!.Serves.Count));
        Assert.Null(notes["b"].RefactorFirst);
        Assert.Empty(notes["c"].Needs);
        foreach (var wrong in (string[])["no", "{}", """{"items":3}""", """{"items":[{"needs":[]}]}""", """{"items":[3]}""", """{"items":[{"id":"a","needs":[3]}]}"""])
            Assert.Null(BacklogOverview.Read(wrong, request));

        var asked = BacklogOverview.Question(request);
        Assert.Contains("title of a", asked);
        Assert.Contains("d, running, title of d, src/d", asked);
        // One with a note but no plan yet: enough of it to build on, and not to propose its refactoring twice.
        Assert.Contains("title of e, xxx", asked);
        Assert.Contains("It refactors first: One writer", asked);
        Assert.True(asked.Length < 6000);
    }

    [Fact]
    public void Major_work_says_what_is_refactored_first_and_its_agent_is_told()
    {
        var (id, other) = (Add(), Add());
        var plan = APlan("src") with { Size = "l" };
        Assert.Contains("refactoring", _service.SetPlan(id, plan, 0).Problem);
        Assert.Contains("size", _service.SetPlan(id, plan with { Size = "huge" }, 0).Problem);
        Assert.Equal(BacklogService.Outcome.Done, _service.SetPlan(other, APlan("doc") with { Size = "xl", RefactorFirst = new("The code is ready for it", []) }, 0).Outcome);

        var (outcome, item, _) = _service.SetPlan(id, plan with { RefactorFirst = new("One reader for both", [other, "unknown"]) }, 0);
        Assert.Equal(BacklogService.Outcome.Done, outcome);
        Assert.Equal([id, other], item!.Plan!.RefactorFirst!.Serves);

        // Nothing named is nothing to do first.
        Assert.Null(_service.SetPlan(id, plan with { Size = "s", RefactorFirst = new(" ", [other]) }, 1).Item!.Plan!.RefactorFirst);

        var (read, _) = ClaudePlanWriter.Read("""{"summary":"s","touches":["src"],"size":"xl","refactorFirst":{"what":"w","serves":["a"]}}""", Head, default, "m");
        Assert.Equal(("xl", "w"), (read!.Size, read.RefactorFirst!.What));
        Assert.Null(ClaudePlanWriter.Read("""{"summary":"s","touches":["src"],"size":"s","refactorFirst":null}""", Head, default, "m").Plan!.RefactorFirst);

        var proposed = item with { Plan = null, Overview = new OverviewNote([], new("One reader for both", [id, other])) };
        Assert.Contains("proposes to refactor this first: One reader for both", ClaudePlanWriter.Question(new PlanRequest(proposed, [], SharedFiles.For([]))));
    }
}
