using BeagleTerm.Capabilities;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

public sealed class BacklogFitRuleTests
{
    private static (string, BacklogFit) At(string host, double? load, bool place = true, string? refusal = null) => (host, new BacklogFit(refusal, place, load, ""));

    [Fact]
    public void AHostWithAPlace_GoesBeforeALessBusyOneWhereItWouldWait() =>
        Assert.Equal("b", BacklogFitRule.Best([At("a", 0.1, place: false), At("b", 0.8)], null));

    [Fact]
    public void AlmostTheSameLoad_KeepsTheChosenHost_ElseTheFirstByName()
    {
        Assert.Equal("b", BacklogFitRule.Best([At("a", 0.30), At("b", 0.35)], "b"));
        Assert.Equal("a", BacklogFitRule.Best([At("b", 0.35), At("a", 0.30)], null));
        Assert.Equal("a", BacklogFitRule.Best([At("a", 0.30), At("b", 0.60)], "b"));
    }

    [Fact]
    public void AMeasuredHost_GoesBeforeOneNobodyCouldMeasure() => Assert.Equal("b", BacklogFitRule.Best([At("a", null), At("b", 0.9)], "a"));

    [Fact]
    public void NoHostThatCanTakeIt_IsNoSuggestion() => Assert.Null(BacklogFitRule.Best([At("a", 0.1, refusal: "paused")], "a"));
}
