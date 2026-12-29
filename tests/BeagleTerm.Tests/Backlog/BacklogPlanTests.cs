using Xunit;
using BeagleTerm.SessionServer.Backlog;

namespace BeagleTerm.Tests.Backlog;

/// <summary>The plan (DESIGN.md §9.1): order from the queue's own rule, lengths only from measured runs, and what a move changes.</summary>
public sealed class BacklogPlanTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc);
    private int _n;

    private BacklogItem Item(string project, string state = BacklogStates.Queued, string priority = BacklogPriority.Normal, DateTime? started = null)
    {
        _n++;
        return new BacklogItem
        {
            Id = $"bl_{_n:00}", Project = project, ProjectName = project, Agent = BacklogAgents.Claude, Prompt = "do it", Title = "t" + _n,
            Priority = priority, Rank = _n * BacklogOrder.RankStep, State = state, CreatedAt = Now.AddMinutes(-60 + _n), StartedAt = started,
        };
    }

    private static BacklogRun[] Runs(string project, params int[] minutes) =>
        minutes.Select((m, i) => new BacklogRun($"{project}-{i}", project, BacklogAgents.Claude, Now.AddDays(-1), Now.AddDays(-1).AddMinutes(m))).ToArray();

    private static BacklogPlanInput Input(BacklogItem[] items, BacklogRun[] runs, int maxRunning = 1, BacklogPause? pause = null) =>
        new(items, items.Where(i => i.State == BacklogStates.Running).Select(i => i.Id).ToHashSet(), pause ?? BacklogPause.None,
            new Dictionary<string, DateTime>(), maxRunning, runs, Now);

    private static BacklogPlanned Of(IReadOnlyList<BacklogPlanned> plan, BacklogItem item) => plan.Single(p => p.Item.Id == item.Id);

    [Fact]
    public void Items_follow_each_other_by_the_measured_length()
    {
        var (a, b) = (Item("a"), Item("a"));
        var plan = BacklogPlan.Of(Input([a, b], Runs("a", 30, 30, 30)));

        Assert.Equal(new BacklogPlanned(a, 1, new(Now, Now), new(Now.AddMinutes(30), Now.AddMinutes(30)), null), Of(plan, a));
        Assert.Equal(new BacklogPlanned(b, 2, new(Now.AddMinutes(30), Now.AddMinutes(30)), new(Now.AddMinutes(60), Now.AddMinutes(60)), null), Of(plan, b));
    }

    [Fact]
    public void An_item_without_an_agent_takes_as_long_as_the_agent_that_would_start_it()
    {
        var open = Item("a") with { Agent = null };
        var input = Input([open], Runs("a", 30, 30, 30));
        Assert.Equal(new(Now.AddMinutes(30), Now.AddMinutes(30)), Of(BacklogPlan.Of(input with { Picks = BacklogAgents.Claude }), open).Ends);
    }

    [Fact]
    public void The_order_the_runs_are_kept_in_changes_nothing()
    {
        BacklogItem[] items = [Item("a"), Item("a"), Item("b")];
        BacklogRun[] runs = [.. Runs("a", 10, 45, 20, 90, 30), .. Runs("b", 5, 60, 15)];
        Assert.Equal(BacklogPlan.Of(Input(items, runs)), BacklogPlan.Of(Input(items, [.. runs.Reverse()])));
    }

    [Fact]
    public void With_too_few_measured_runs_no_end_is_named_and_nothing_starts_after_it()
    {
        var (a, b) = (Item("a"), Item("a"));
        var plan = BacklogPlan.Of(Input([a, b], Runs("a", 30, 30)));

        Assert.Equal(new BacklogPlanned(a, 1, new(Now, Now), new(null, null), BacklogUnknowns.NoBasis), Of(plan, a));
        Assert.Equal(new BacklogPlanned(b, 2, new(null, null), new(null, null), BacklogUnknowns.NoPlace), Of(plan, b));
    }

    [Fact]
    public void A_running_item_is_compared_only_with_runs_longer_than_it_took_so_far()
    {
        var running = Item("a", BacklogStates.Running, started: Now.AddMinutes(-40));
        var next = Item("a");
        var plan = BacklogPlan.Of(Input([running, next], Runs("a", 10, 20, 60, 60, 60)));
        Assert.Equal(Now.AddMinutes(20), Of(plan, running).Ends.HalfBy);
        Assert.Equal(Now.AddMinutes(20), Of(plan, next).Starts.MostBy);

        plan = BacklogPlan.Of(Input([running, next], Runs("a", 10, 20, 30, 60, 60)));
        Assert.Equal(new BacklogRange(null, null), Of(plan, running).Ends);
        Assert.Equal(BacklogUnknowns.LongerThanMeasured, Of(plan, running).Unknown);
        Assert.Equal(BacklogUnknowns.NoPlace, Of(plan, next).Unknown);
    }

    [Fact]
    public void The_order_is_the_queues_own_across_projects()
    {
        var items = new[] { Item("a"), Item("a"), Item("b"), Item("c", priority: BacklogPriority.Urgent), Item("b"), Item("a", priority: BacklogPriority.Low) };
        var input = Input(items, []);

        // What the service would do, one start at a time.
        var (left, last, expected) = (items.ToList(), new Dictionary<string, DateTime>(), new List<string>());
        while (BacklogOrder.Next(left, input.Pause, last, Now) is { } next)
        {
            expected.Add(next.Id);
            last[next.Project] = Now.AddSeconds(expected.Count);
            left.Remove(next);
        }
        Assert.Equal(expected, BacklogPlan.Of(input).Select(p => p.Item.Id));
    }

    [Fact]
    public void A_paused_project_has_no_place_and_gives_its_turn_away()
    {
        var (a, b) = (Item("a"), Item("b"));
        var plan = BacklogPlan.Of(Input([a, b], Runs("a", 5, 5, 5), pause: new BacklogPause(false, new HashSet<string> { "a" })));
        Assert.Equal((null, BacklogUnknowns.Paused), (Of(plan, a).Place, Of(plan, a).Unknown));
        Assert.Equal(1, Of(plan, b).Place);
    }

    [Fact]
    public void An_item_held_back_after_a_failed_start_lets_the_next_one_go_first()
    {
        var held = Item("a") with { NotBefore = Now.AddMinutes(1) };
        var next = Item("a");
        var plan = BacklogPlan.Of(Input([held, next], Runs("a", 30, 30, 30)));
        Assert.Equal(1, Of(plan, next).Place);
        Assert.Equal(Now.AddMinutes(30), Of(plan, held).Starts.HalfBy);
    }

    [Fact]
    public void A_cap_lowered_under_what_runs_waits_for_the_ones_over_it()
    {
        var running = new[] { 10, 20, 30 }.Select(m => Item("p" + m, BacklogStates.Running, started: Now)).ToArray();
        var next = Item("a");
        var runs = running.Zip([10, 20, 30]).SelectMany(p => Runs(p.First.Project, p.Second, p.Second, p.Second)).ToArray();
        Assert.Equal(Now.AddMinutes(20), Of(BacklogPlan.Of(Input([.. running, next], runs, maxRunning: 2)), next).Starts.HalfBy);
    }

    [Fact]
    public void An_item_the_move_does_not_touch_keeps_its_times_to_the_second()
    {
        var items = Enumerable.Range(0, 5).Select(_ => Item("a")).ToArray();
        var input = Input(items, Runs("a", 3, 11, 26, 48, 95));
        var moved = BacklogOrder.Move(items, items[4], items[2].Id, null, null)!;
        Assert.Empty(moved.Respaced);
        var (was, now) = (BacklogPlan.Of(input), BacklogPlan.Of(input with { Items = [.. items[..4], moved.Item] }));

        Assert.Equal(Of(was, items[0]), Of(now, items[0]));
        Assert.Equal(Of(was, items[1]), Of(now, items[1]));
        Assert.True(Of(now, items[4]).Starts.HalfBy < Of(was, items[4]).Starts.HalfBy);
        Assert.True(Of(now, items[2]).Starts.HalfBy > Of(was, items[2]).Starts.HalfBy);
        Assert.True(Of(now, items[3]).Starts.HalfBy > Of(was, items[3]).Starts.HalfBy);
    }

    [Fact]
    public void Usual_is_the_projects_own_once_it_has_enough_runs_and_the_hosts_before_that()
    {
        var runs = Runs("a", 10, 20, 30, 40, 50).Concat(Runs("b", 600)).ToArray();
        Assert.Equal(new BacklogUsual("project", 5, 1800, 2400, null), BacklogPlan.UsualOf(runs, "a", BacklogAgents.Claude));
        Assert.Equal(("host", 6), (BacklogPlan.UsualOf(runs, "b", BacklogAgents.Claude)!.Scope, BacklogPlan.UsualOf(runs, "b", BacklogAgents.Claude)!.Runs));
        Assert.Null(BacklogPlan.UsualOf(runs[..2], "a", BacklogAgents.Claude));
    }

    [Fact]
    public void An_item_is_never_measured_by_another_agents_runs()
    {
        var item = Item("a") with { Agent = "agy" };
        var runs = Runs("a", 30, 30, 30);
        Assert.Null(BacklogPlan.UsualOf(runs, "a", "agy"));
        Assert.Equal(BacklogUnknowns.NoBasis, Of(BacklogPlan.Of(Input([item], runs)), item).Unknown);

        var elsewhere = Runs("b", 5, 5, 5).Select(r => r with { Agent = "agy" });
        Assert.Equal(Now.AddMinutes(5), Of(BacklogPlan.Of(Input([item], [.. runs, .. elsewhere])), item).Ends.MostBy);
    }

    [Fact]
    public void An_undo_after_a_move_that_spread_the_ranks_lands_between_the_same_neighbours()
    {
        // No room between a and b, so putting c there spreads the band first.
        var items = new[] { Item("p") with { Rank = 1 }, Item("p") with { Rank = Math.BitIncrement(1) }, Item("p") with { Rank = 5 }, Item("p") with { Rank = 9 } };
        var moved = BacklogOrder.Move(items, items[2], items[1].Id, null, null)!;
        Assert.NotEmpty(moved.Respaced);
        var after = items.Select(i => moved.Respaced.FirstOrDefault(r => r.Id == i.Id) ?? i).Where(i => i.Id != items[2].Id).Append(moved.Item).ToList();
        Assert.Equal([items[0].Id, items[2].Id, items[1].Id, items[3].Id], BacklogOrder.WithinProject(after).Select(i => i.Id));

        var (priority, rank) = BacklogOrder.PutBack(items, items[2], moved);
        var back = BacklogOrder.Move(after, moved.Item, null, null, priority, rank)!;
        Assert.Equal(items.Select(i => i.Id), BacklogOrder.WithinProject(after.Select(i => i.Id == back.Item.Id ? back.Item : i)).Select(i => i.Id));
    }

    [Fact]
    public void A_full_queue_is_planned_with_a_place_for_every_item()
    {
        var items = Enumerable.Range(0, 1000).Select(i => Item("p" + i % 15)).ToArray();
        var plan = BacklogPlan.Of(Input(items, Runs("p0", 5, 10, 20, 40), maxRunning: 4));
        Assert.Equal(Enumerable.Range(1, 1000), plan.Select(p => p.Place!.Value));
        Assert.All(plan, p => Assert.NotNull(p.Ends.MostBy));
    }
}
