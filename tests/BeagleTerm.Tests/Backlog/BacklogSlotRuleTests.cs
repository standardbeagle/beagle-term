using BeagleTerm.SessionServer.Backlog;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>Which idle agents are finished (docs/design/backlog/DESIGN.md §5.2): one that says all of it, and no other.</summary>
public sealed class BacklogSlotRuleTests
{
    private static readonly BacklogAgentFacts Done = new("ready", OwnWord: true, TurnEnded: true, WakeUps: 0, Asked: false);

    [Fact]
    public void An_agent_that_says_its_turn_ended_with_nothing_left_is_done() =>
        Assert.Equal((BacklogSlotKind.Done, null), BacklogSlotRule.Decide(Done));

    public static TheoryData<string, object> NotDone => new()
    {
        { "gone", BacklogSlotKind.Working },
        { "unknown", BacklogSlotKind.Working },
        { "working", BacklogSlotKind.Working },
        { "background", BacklogSlotKind.Waiting },
        { "needs-input", BacklogSlotKind.Waiting },
        { "asked", BacklogSlotKind.Waiting },
        { "open question", BacklogSlotKind.Waiting },
        { "subtask", BacklogSlotKind.Waiting },
        { "child", BacklogSlotKind.Waiting },
        { "wake-up", BacklogSlotKind.Waiting },
        { "auto-continue", BacklogSlotKind.Waiting },
        { "screen only", BacklogSlotKind.Unsure },
        { "no account", BacklogSlotKind.Unsure },
        { "wake-ups not told", BacklogSlotKind.Unsure },
        { "question not told", BacklogSlotKind.Unsure },
    };

    [Theory]
    [MemberData(nameof(NotDone))]
    public void Anything_else_keeps_its_slot_and_an_idle_one_says_why(string which, object kind)
    {
        var facts = which switch
        {
            "gone" => null,
            "unknown" => Done with { Activity = null },
            "working" => Done with { Activity = "working" },
            "background" => Done with { Activity = "working", InBackground = true },
            "needs-input" => Done with { Activity = "needs-input" },
            "asked" => Done with { Asked = true },
            "open question" => Done with { OpenQuestion = true },
            "subtask" => Done with { Subtasks = 1 },
            "child" => Done with { Children = 1 },
            "wake-up" => Done with { WakeUps = 1 },
            "auto-continue" => Done with { AutoContinue = true },
            "screen only" => Done with { OwnWord = false },
            "no account" => Done with { TurnEnded = false, WakeUps = null, Asked = null },
            "wake-ups not told" => Done with { WakeUps = null },
            "question not told" => Done with { Asked = null },
            _ => throw new ArgumentOutOfRangeException(nameof(which), which, null),
        };
        var (decided, why) = BacklogSlotRule.Decide(facts);
        Assert.Equal((BacklogSlotKind)kind, decided);
        Assert.Equal(decided == BacklogSlotKind.Working, why is null);
    }

    private static readonly DateTime T0 = new(2026, 12, 24, 13, 0, 0, DateTimeKind.Utc);

    /// <summary>A shell of its runs, and the host has been quiet since <c>T0</c>.</summary>
    private static readonly BacklogAgentFacts Quiet = Done with
        { Activity = "working", InBackground = true, Behind = true, QuietSince = T0, WaitsFor = "“suite”" };

    /// <summary>The slot of an agent that rests like this from <c>T0</c>, looked at then and after <paramref name="minutes"/>.</summary>
    private static BacklogSlot After(double minutes, BacklogAgentFacts facts, BacklogAgentFacts? before = null) =>
        BacklogSlot.Next(BacklogSlot.Next(null, before ?? facts, T0, TimeSpan.FromMinutes(2)), facts, T0.AddMinutes(minutes), TimeSpan.FromMinutes(2))!;

    [Fact]
    public void An_agent_that_waits_for_work_elsewhere_frees_its_slot_after_a_quiet_minute_and_is_not_finished()
    {
        Assert.Equal((false, "idle, keeps its slot: it waits for “suite”"), (After(0.9, Quiet).Free, After(0.9, Quiet).Text));
        var free = After(1, Quiet);
        Assert.Equal((true, false, "it waits for “suite”; its slot is free", T0), (free.Free, free.Finished, free.Text, free.Since));
        Assert.True(After(1, Done with { WakeUps = 1 }).Free); // nothing of its runs at all
    }

    [Fact]
    public void An_agent_that_is_known_to_only_wait_frees_its_slot_at_once_also_within_its_turn()
    {
        var behind = After(0, Quiet with { QuietSince = null, OnlyWaitsFor = "a fleet run" });
        Assert.Equal((true, false, false, "it waits for “suite”; its slot is free"), (behind.Free, behind.Finished, behind.MidTurn, behind.Text));
        var inTurn = After(0, Done with { Activity = "working", TurnEnded = false, Subtasks = 1, OnlyWaitsFor = "a fleet run" });
        Assert.Equal((true, false, true, "it waits for a fleet run; its slot is free"), (inTurn.Free, inTurn.Finished, inTurn.MidTurn, inTurn.Text));
        Assert.True(After(0, Done with { WakeUps = 1, OnlyWaitsFor = "the time it set itself" }).Free);
        Assert.True(After(0, Done with { Children = 1, Behind = true, OnlyWaitsFor = "a tman run" }).Free);

        // It goes on: it counts from that look, whatever the count is. And a job that turns out to be work here is judged by the older rule.
        Assert.Null(BacklogSlot.Next(inTurn, Done with { Activity = "working" }, T0.AddSeconds(5), TimeSpan.FromMinutes(2)));
        Assert.False(BacklogSlot.Next(behind, Quiet with { QuietSince = null }, T0.AddSeconds(5), TimeSpan.FromMinutes(2))!.Free);
    }

    [Fact]
    public void A_working_helper_a_restart_or_a_question_outweighs_a_known_wait()
    {
        var waits = Quiet with { OnlyWaitsFor = "a fleet run" };
        Assert.False(After(12 * 60, waits with { Helpers = true }).Free);
        Assert.False(After(12 * 60, waits with { AutoContinue = true }).Free);
        var asked = Done with { Asked = true, Behind = true, OnlyWaitsFor = "a fleet run" };
        Assert.Equal((false, true), (After(14.9, asked).Free, After(15, asked).Free));
    }

    public static TheoryData<string> Keeps => ["busy", "quiet for half a minute", "helpers", "subtask", "auto-continue", "screen only", "asked, busy", "asked, helpers", "asked in a turn that builds", "job, no process table"];

    [Theory]
    [MemberData(nameof(Keeps))]
    public void Work_that_may_use_this_host_keeps_its_slot_however_long_it_takes(string which)
    {
        var late = T0.AddHours(12);
        var facts = which switch
        {
            "busy" => Quiet with { QuietSince = null },
            "quiet for half a minute" => Quiet with { QuietSince = late.AddSeconds(-30) },
            "helpers" => Quiet with { Helpers = true },
            "subtask" => Done with { Subtasks = 1 },
            "auto-continue" => Done with { AutoContinue = true },
            "screen only" => Done with { OwnWord = false },
            "asked, busy" => Done with { Asked = true, Behind = true },
            "asked in a turn that builds" => Done with { Activity = "needs-input", Subtasks = 1 },
            "asked, helpers" => Done with { Activity = "needs-input", Helpers = true },
            "job, no process table" => Quiet with { QuietSince = null, Unmeasured = true },
            _ => throw new ArgumentOutOfRangeException(nameof(which), which, null),
        };
        Assert.False(After(12 * 60, facts).Free);
    }

    [Fact]
    public void An_agent_that_waits_for_the_user_frees_its_slot_after_a_quarter_of_an_hour()
    {
        foreach (var facts in new[] { Done with { Asked = true }, Done with { OpenQuestion = true, TurnEnded = false }, Done with { Activity = "needs-input", Subtasks = 1, QuietSince = T0 } })
        {
            Assert.False(After(14.9, facts).Free);
            Assert.Equal((true, false), (After(15, facts).Free, After(15, facts).Finished));
        }
        // A host that never says what processes use (macOS) still frees it.
        Assert.True(After(15, Done with { Activity = "needs-input", Subtasks = 1, Unmeasured = true }).Free);
        // A quiet quarter of an hour spent on something else is not one spent waiting for an answer.
        Assert.False(After(15, Done with { Asked = true }, before: Quiet).Free);
    }

    [Fact]
    public void An_agent_whose_turn_is_over_with_a_posted_question_open_frees_its_slot_at_once()
    {
        var free = After(0, Done with { OpenQuestion = true });
        Assert.Equal((true, false, "a question it posted is open; its slot is free"), (free.Free, free.Finished, free.Text));
        foreach (var keeps in new[] { Done with { OpenQuestion = true, Behind = true }, Done with { OpenQuestion = true, Helpers = true }, Done with { OpenQuestion = true, Subtasks = 1 }, Done with { OpenQuestion = true, Activity = "working" } })
            Assert.False(BacklogSlot.Next(null, keeps, T0, TimeSpan.FromMinutes(2)) is { Free: true });
    }

    /// <summary>agy: its turn is over and nothing runs, and whether it asked something is not told.</summary>
    [Fact]
    public void An_agent_that_leaves_only_open_whether_it_asked_frees_its_slot_like_one_that_did_and_is_not_called_finished()
    {
        var agy = Done with { Asked = null, NeverSaysAsked = true };
        Assert.Equal((false, "idle, keeps its slot: its turn is over, and it may have asked you something"), (After(14.9, agy).Free, After(14.9, agy).Text));
        Assert.Equal((true, false, "its turn is over, and it may have asked you something; its slot is free"), (After(15, agy).Free, After(15, agy).Finished, After(15, agy).Text));
        foreach (var keeps in new[] { agy with { OwnWord = false }, agy with { WakeUps = null }, agy with { TurnEnded = false }, agy with { NeverSaysAsked = false }, agy with { Children = 1, Behind = true }, agy with { Subtasks = 1 } })
            Assert.False(After(12 * 60, keeps).Free);
        // The user prompted it in between, and that turn ended too: it is measured afresh.
        Assert.False(BacklogSlot.Next(After(15, agy with { IdleSince = T0 }), agy with { IdleSince = T0.AddMinutes(16) }, T0.AddMinutes(17), TimeSpan.FromMinutes(2))!.Free);
    }

    [Fact]
    public void A_free_slot_stays_free_while_the_same_rest_goes_on_for_another_reason()
    {
        var grace = TimeSpan.FromMinutes(2);
        var asked = After(15, Quiet with { Activity = "needs-input", InBackground = false });
        Assert.True(asked.Free);
        var settled = BacklogSlot.Next(asked, Quiet, T0.AddMinutes(16), grace)!; // its job elsewhere still runs
        Assert.Equal((true, "it waits for “suite”; its slot is free"), (settled.Free, settled.Text));
        var over = BacklogSlot.Next(settled, Done, T0.AddMinutes(17), grace)!;
        Assert.Equal((true, false, "its turn is over; its slot is free"), (over.Free, over.Finished, over.Text));
        Assert.True(BacklogSlot.Next(over, Done, T0.AddMinutes(19), grace)!.Finished);
        // The user dismissed the question: the agent says nothing of how its turn ended.
        var dismissed = Done with { TurnEnded = false, WakeUps = null, Asked = null, IdleSince = null };
        Assert.True(BacklogSlot.Next(asked, dismissed, T0.AddMinutes(16), grace)!.Free);
        Assert.False(After(60, dismissed).Free);
        // It worked in between, or the job uses this host: the slot is needed again.
        Assert.False(BacklogSlot.Next(asked, Done with { IdleSince = T0.AddMinutes(16) }, T0.AddMinutes(16), grace)!.Free);
        Assert.False(BacklogSlot.Next(settled, Quiet with { QuietSince = null }, T0.AddMinutes(17), grace)!.Free);
    }
}
