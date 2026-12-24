using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>Whose plan is written next and how often, and that a plan written by an agent is weighed like any other.</summary>
public sealed class BacklogPlannerTests : IDisposable
{
    private static readonly string Head = new('a', 40);
    private readonly TestTempDir _temp = TestTempDir.Create("backlog-planner");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero));
    private readonly Copies _copies;

    public BacklogPlannerTests() => _copies = new Copies(_temp.Path);
    public void Dispose() => _temp.Dispose();

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private sealed class Copies(string root) : IBacklogWorktrees
    {
        public readonly List<string> Open = [];
        public Task<BacklogWorktree?> CreateAsync(string checkout, string itemId, CancellationToken ct, Func<BacklogWorktree, bool>? record = null, string? at = null)
        {
            var planned = new BacklogWorktree(Path.Combine(root, itemId), "plan/" + itemId, at!, checkout);
            if (record is not null && !record(planned)) throw new BacklogWorktreeNotRecordedException();
            Open.Add(planned.Path);
            return Task.FromResult<BacklogWorktree?>(planned);
        }
        public Task<string> CleanupAsync(BacklogWorktree worktree, CancellationToken ct)
        {
            Open.Remove(worktree.Path);
            return Task.FromResult("removed");
        }
    }

    private sealed class Writer(Func<PlanRequest, (WorkPlan?, string?)> write) : IPlanWriter
    {
        public readonly List<string> Asked = [];
        public Task<(WorkPlan? Plan, string? Problem)> WriteAsync(PlanRequest request, string folder, string commit, CancellationToken ct)
        {
            Asked.Add(request.Item.Id);
            return Task.FromResult(write(request));
        }
    }

    private WorkPlan Plan(params string[] touches) => new() { Revision = 0, Summary = "x", Touches = touches, CheckedCommit = Head, CheckedAt = Now, WrittenBy = "agent", WrittenAt = Now };

    private BacklogService NewService(Writer writer, BacklogStore? store = null) => new(store ?? new BacklogStore(null), _time, 5, plansFirst: true)
    {
        NudgeOnChange = false,
        PlanWriter = writer,
        PlanFolders = _copies,
        ReadMain = (_, _, _) => Task.FromResult(new MainNow(Head, [])),
        ProjectRoot = _ => _temp.Path,
    };

    private string Add(BacklogService s, string priority = BacklogPriority.Normal)
    {
        _time.Advance(TimeSpan.FromMilliseconds(1));
        return s.Add(new BacklogService.AddRequest("a", "a", BacklogAgents.Claude, "do it", null, null, priority, null, null, null)).Item!.Id;
    }

    [Fact]
    public async Task Entered_items_are_planned_one_after_the_other_and_become_ready_when_they_fit()
    {
        var n = 0;
        var writer = new Writer(_ => (Plan("src/" + n++), null));
        var s = NewService(writer);
        var (low, urgent) = (Add(s, BacklogPriority.Low), Add(s, BacklogPriority.Urgent));
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.False(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal([urgent, low], writer.Asked);
        Assert.All(s.List(), i => Assert.Equal(BacklogStates.Ready, i.State));
        Assert.Empty(_copies.Open);
        Assert.All(s.List(), i => Assert.Null(i.PlanWorktree));
    }

    [Fact]
    public async Task A_failed_plan_says_why_and_is_tried_a_limited_number_of_times_but_always_when_asked()
    {
        var writer = new Writer(_ => (null, "The planning agent gave no answer"));
        var s = NewService(writer);
        var id = Add(s);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Equal("The planning agent gave no answer", s.Store.Get(id)!.PlanProblem);
        Assert.False(await s.PlanNextAsync(CancellationToken.None)); // not at once again
        for (var i = 0; i < 10; i++)
        {
            _time.Advance(s.PlanChecks.Apart);
            await s.PlanNextAsync(CancellationToken.None);
        }
        Assert.Equal(s.PlanChecks.AtMost, writer.Asked.Count);

        Assert.Equal(BacklogService.Outcome.Done, s.AskForPlan(id));
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.False(await s.PlanNextAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_plan_the_rule_cannot_use_is_refused_and_the_item_stays_entered()
    {
        var s = NewService(new Writer(_ => (Plan("../elsewhere"), null)));
        var id = Add(s);
        await s.PlanNextAsync(CancellationToken.None);
        var item = s.Store.Get(id)!;
        Assert.Equal((BacklogStates.Entered, null), (item.State, item.Plan));
        Assert.Contains("not a path in the repository", item.PlanProblem);
    }

    [Fact]
    public async Task An_item_removed_while_it_is_planned_leaves_no_copy_behind_and_a_killed_daemons_copy_is_removed()
    {
        BacklogService? s = null;
        s = NewService(new Writer(r => { s!.Remove(r.Item.Id); return (Plan("src/x"), null); }));
        Add(s);
        Assert.True(await s.PlanNextAsync(CancellationToken.None));
        Assert.Empty(s.List());
        Assert.Empty(_copies.Open);

        var store = new BacklogStore(Path.Combine(_temp.Path, "backlog.db"));
        var before = NewService(new Writer(_ => (null, "x")), store);
        var id = Add(before);
        var left = new BacklogWorktree(Path.Combine(_temp.Path, "left"), "plan/left", Head, _temp.Path);
        _copies.Open.Add(left.Path);
        store.Put(store.Get(id)! with { PlanWorktree = left });
        before.Planner = new PlannerSettings(OnItsOwn: false);
        Assert.False(await before.PlanNextAsync(CancellationToken.None));
        Assert.Empty(_copies.Open);
    }

    [Fact]
    public void Limits_hold_planning_back_except_for_what_was_asked_for_and_what_is_urgent()
    {
        BacklogItem Item(string id, string state = BacklogStates.Entered, string priority = BacklogPriority.Normal) => new()
        {
            Id = id, Project = "a", ProjectName = "a", Agent = BacklogAgents.Claude, Prompt = "x", Title = id, Priority = priority, State = state, CreatedAt = Now,
        };
        string? Next(IReadOnlyList<BacklogItem> items, PlannerSettings settings, bool accountShort = false) =>
            PlanTurn.Next(items, _ => new ReadyVerdict(NotReady.NoPlan), BacklogPause.None, settings, PlanChecks.Default, accountShort, Now)?.Id;

        var normal = Item("normal");
        var urgent = Item("urgent", priority: BacklogPriority.Urgent);
        var asked = Item("asked", priority: BacklogPriority.Low) with { PlanAskedAt = Now };
        var ready = Item("ready", BacklogStates.Ready);
        var one = new PlannerSettings(ReadyEnough: 1);
        Assert.Equal("asked", Next([normal, urgent, asked, ready], one));
        Assert.Equal("urgent", Next([normal, urgent, ready], one));
        Assert.Null(Next([normal, ready], one));
        Assert.Null(Next([normal, urgent, ready], one with { UrgentAnyway = false }));
        Assert.Null(Next([normal, urgent], one, accountShort: true));
        Assert.Equal("asked", Next([normal, asked], new PlannerSettings(OnItsOwn: false), accountShort: true));
        Assert.Null(Next([normal, urgent], new PlannerSettings(OnItsOwn: false)));
        Assert.Null(Next([normal, Item("spent", BacklogStates.Running) with { PlanLooks = [Now.AddHours(-1)] }], new PlannerSettings(PerDay: 1)));
    }

    [Fact]
    public void An_answer_is_read_even_with_words_around_it_and_anything_else_is_no_plan()
    {
        var (plan, _) = ClaudePlanWriter.Read("Here: {\"summary\":\"s\",\"touches\":[\"a/b.cs\"],\"needs\":{\"cores\":4,\"memMb\":null,\"kind\":\"windows\"},\"questions\":[\"which?\"]} done", Head, Now, "m");
        Assert.Equal(["a/b.cs"], plan!.Touches);
        Assert.Equal(new WorkNeeds(4, null, "windows"), plan.Needs);
        Assert.Equal(["which?"], plan.Questions);
        foreach (var bad in new[] { "", "no", "{", "{\"touches\":[1]}", "[]" })
            Assert.Null(ClaudePlanWriter.Read(bad, Head, Now, "m").Plan);
    }
}
