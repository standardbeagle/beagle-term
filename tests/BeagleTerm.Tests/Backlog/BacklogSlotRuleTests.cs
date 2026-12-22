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
}
